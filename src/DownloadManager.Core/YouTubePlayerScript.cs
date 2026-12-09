using Acornima;
using Acornima.Ast;
using Jint;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

// The extractor is ours. Jint only interprets the selected player functions inside .NET;
// no browser, native JS executable, CLR interop, filesystem or network is exposed to them.
internal sealed class YouTubePlayerScript
{
    private sealed record Definition(string Name, Node Value, Node Binding, Node Scope);
    private sealed record PrototypeMember(Node Binding, string Code, Expression Right, Expression? ComputedKey, Node Scope);
    private sealed record PreparedBundle(string[] RootObjects, string Code);

    private static readonly Regex AlrSetPattern = new(@"\.set\(\s*[""']alr[""']\s*,\s*[""']yes[""']", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RootIdentifierPattern = new(@"^[a-zA-Z_$][\w$]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly object CacheLock = new();
    private static (string Source, YouTubePlayerScript Script)? _cached;
    private readonly string _source;
    private readonly Node _root;
    private readonly Dictionary<Node, Node?> _parents = [];
    private readonly List<Definition> _definitions = [];
    private readonly Dictionary<string, List<Definition>> _definitionsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PrototypeMember>> _prototypeMembers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Node, PreparedBundle> _preparedBundles = new();
    private readonly ConcurrentDictionary<string, string> _nCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sCache = new(StringComparer.Ordinal);

    public static YouTubePlayerScript For(string source)
    {
        lock (CacheLock)
        {
            if (_cached is { } entry && (ReferenceEquals(entry.Source, source) || entry.Source == source))
                return entry.Script;
        }
        var parsed = new YouTubePlayerScript(source);
        lock (CacheLock) _cached = (source, parsed);
        return parsed;
    }

    public static int? ExtractTimestamp(string source)
    {
        if (source.Length > 8_000_000) throw Unsupported();
        var match = Regex.Match(source, @"(?:signatureTimestamp|sts)\s*:\s*(\d{4,8})", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : null;
    }

    public YouTubePlayerScript(string source)
    {
        if (source.Length > 8_000_000) throw Unsupported();
        _source = source;
        try { _root = new Parser().ParseScript(source); }
        catch (ParseErrorException) { throw Unsupported(); }
        Index(_root, null, _root, []);
    }

    internal static InvalidDataException Unsupported() => new(L.Get("YouTubePlayerUnsupported"));
    public int? Timestamp => ExtractTimestamp(_source);

    private static bool IsSimplePath(Expression expression) => expression switch
    {
        Identifier => true,
        MemberExpression { Computed: false } m => IsSimplePath(m.Object),
        _ => false
    };

    private bool TryGetPrototypeTarget(Expression expression, out string target)
    {
        if (expression is MemberExpression { Computed: false, Property: Identifier { Name: "prototype" } } proto && IsSimplePath(proto.Object))
        {
            target = Text(proto.Object);
            return true;
        }
        target = "";
        return false;
    }

    private void AddDefinition(string name, Node value, Node binding, Node scope)
    {
        var def = new Definition(name, value, binding, scope);
        _definitions.Add(def);
        if (!_definitionsByName.TryGetValue(name, out var list)) _definitionsByName[name] = list = [];
        list.Add(def);
    }

    private void AddPrototypeMember(string ctorName, Node binding, string code, Expression right, Expression? computedKey, Node scope)
    {
        if (!_prototypeMembers.TryGetValue(ctorName, out var list)) _prototypeMembers[ctorName] = list = [];
        list.Add(new(binding, code, right, computedKey, scope));
    }

    private static void SetAlias(Dictionary<Node, Dictionary<string, string>> aliases, Node scope, string alias, string ctor)
    {
        if (!aliases.TryGetValue(scope, out var map)) aliases[scope] = map = new(StringComparer.Ordinal);
        map[alias] = ctor;
    }

    private static void ClearAlias(Dictionary<Node, Dictionary<string, string>> aliases, Node scope, string alias)
    {
        if (aliases.TryGetValue(scope, out var map)) map.Remove(alias);
    }

    private void Index(Node node, Node? parent, Node scope, Dictionary<Node, Dictionary<string, string>> aliases)
    {
        _parents[node] = parent;
        if (node is VariableDeclarator { Id: Identifier name, Init: { } value })
        {
            if (TryGetPrototypeTarget(value, out var protoTarget))
                SetAlias(aliases, scope, name.Name, protoTarget);
            else
            {
                ClearAlias(aliases, scope, name.Name);
                AddDefinition(name.Name, value, node, scope);
            }
        }
        else if (node is FunctionDeclaration { Id: { } id })
        {
            AddDefinition(id.Name, node, node, scope);
        }
        else if (node is ClassDeclaration { Id: { } classId })
        {
            AddDefinition(classId.Name, node, node, scope);
        }
        else if (node is AssignmentExpression { Left: Identifier target } assignment)
        {
            if (TryGetPrototypeTarget(assignment.Right, out var protoTarget))
                SetAlias(aliases, scope, target.Name, protoTarget);
            else
            {
                ClearAlias(aliases, scope, target.Name);
                AddDefinition(target.Name, assignment.Right, node, scope);
            }
        }
        else if (node is AssignmentExpression { Left: MemberExpression member } memberAssignment)
        {
            if (TryGetPrototypeTarget(member.Object, out var directCtor))
            {
                AddPrototypeMember(directCtor, node, Text(memberAssignment) + ";", memberAssignment.Right, member.Computed ? member.Property : null, scope);
            }
            else if (IsSimplePath(member.Object) && aliases.TryGetValue(scope, out var aliasMap) && aliasMap.TryGetValue(Text(member.Object), out var aliasedCtor))
            {
                var code = member.Computed
                    ? $"{aliasedCtor}.prototype[{Text(member.Property)}]=({Text(memberAssignment.Right)});"
                    : $"{aliasedCtor}.prototype.{Text(member.Property)}=({Text(memberAssignment.Right)});";
                AddPrototypeMember(aliasedCtor, node, code, memberAssignment.Right, member.Computed ? member.Property : null, scope);
            }
            else if (!member.Computed && IsSimplePath(member))
            {
                var leftText = Text(member);
                if (TryGetPrototypeTarget(memberAssignment.Right, out var protoTarget))
                    SetAlias(aliases, scope, leftText, protoTarget);
                else
                {
                    ClearAlias(aliases, scope, leftText);
                    AddDefinition(leftText, memberAssignment.Right, node, scope);
                }
            }
        }

        var childScope = node is IFunction ? node : scope;
        foreach (var child in node.ChildNodes) Index(child, node, childScope, aliases);
    }

    private static IEnumerable<Node> Walk(Node node)
    {
        var pending = new Stack<Node>(); pending.Push(node);
        while (pending.TryPop(out var current)) { yield return current; foreach (var child in current.ChildNodes) pending.Push(child); }
    }

    private string Text(Node node) => _source[node.Start..node.End];

    private bool Visible(Node scope, Node at)
    {
        for (Node? current = at; current != null; current = _parents.GetValueOrDefault(current)) if (current == scope) return true;
        return false;
    }

    private Definition? Find(string name, Node at)
    {
        if (!_definitionsByName.TryGetValue(name, out var candidates)) return null;
        Definition? best = null;
        var bestScopeLen = int.MaxValue;
        var bestDist = int.MaxValue;
        foreach (var d in candidates)
        {
            if (!Visible(d.Scope, at)) continue;
            var scopeLen = d.Scope.End - d.Scope.Start;
            var dist = Math.Abs(d.Binding.Start - at.Start);
            if (best == null || scopeLen < bestScopeLen || (scopeLen == bestScopeLen && dist < bestDist))
            {
                best = d;
                bestScopeLen = scopeLen;
                bestDist = dist;
            }
        }
        return best;
    }

    private bool IsNonReference(Identifier id)
    {
        if (!_parents.TryGetValue(id, out var parent) || parent == null) return false;
        return parent switch
        {
            MemberExpression m when !m.Computed && m.Property == id => true,
            ObjectProperty p when !p.Computed && p.Key == id => true,
            MethodDefinition md when !md.Computed && md.Key == id => true,
            PropertyDefinition pd when !pd.Computed && pd.Key == id => true,
            LabeledStatement ls when ls.Label == id => true,
            BreakStatement bs when bs.Label == id => true,
            ContinueStatement cs when cs.Label == id => true,
            _ => false
        };
    }

    private static HashSet<string> CollectLocals(Node value)
    {
        var locals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in Walk(value).OfType<VariableDeclarator>())
            foreach (var id in Walk(v.Id).OfType<Identifier>()) locals.Add(id.Name);
        foreach (var function in Walk(value).OfType<IFunction>())
        {
            if (function is FunctionDeclaration { Id: { } fnId } && function != value) locals.Add(fnId.Name);
            if (function is FunctionExpression { Id: { } feId }) locals.Add(feId.Name);
            foreach (var parameter in function.Params)
                foreach (var id in Walk(parameter).OfType<Identifier>()) locals.Add(id.Name);
        }
        foreach (var clause in Walk(value).OfType<CatchClause>())
            if (clause.Param != null) foreach (var id in Walk(clause.Param).OfType<Identifier>()) locals.Add(id.Name);
        foreach (var cd in Walk(value).OfType<ClassDeclaration>())
            if (cd.Id != null && cd != value) locals.Add(cd.Id.Name);
        foreach (var ce in Walk(value).OfType<ClassExpression>())
            if (ce.Id != null) locals.Add(ce.Id.Name);
        return locals;
    }

    private PreparedBundle BuildBundle(string expression, Node at)
    {
        var selected = new Dictionary<Node, string>();
        var visiting = new HashSet<Node>();

        void IncludeDependencies(Node expr, Node reference, HashSet<string> locals, string? selfName = null)
        {
            foreach (var id in Walk(expr).OfType<Identifier>())
            {
                if (id.Name == selfName || locals.Contains(id.Name) || IsNonReference(id)) continue;
                Include(id.Name, reference);
            }
            foreach (var member in Walk(expr).OfType<MemberExpression>().Where(m => !m.Computed && IsSimplePath(m)))
                Include(Text(member), reference);
        }

        void Include(string name, Node reference)
        {
            var d = Find(name, reference);
            if (d == null || !visiting.Add(d.Binding)) return;
            if (visiting.Count > 4096) throw Unsupported();

            IncludeDependencies(d.Value, d.Binding, CollectLocals(d.Value));
            selected[d.Binding] = d.Value is FunctionDeclaration or ClassDeclaration
                ? Text(d.Value)
                : d.Name.Contains('.') ? $"{d.Name}=({Text(d.Value)});" : $"var {d.Name}=({Text(d.Value)});";

            if (_prototypeMembers.TryGetValue(name, out var members))
            {
                foreach (var member in members)
                {
                    if (member.Scope != d.Scope || !visiting.Add(member.Binding)) continue;
                    IncludeDependencies(member.Right, member.Binding, CollectLocals(member.Right), name);
                    if (member.ComputedKey != null) IncludeDependencies(member.ComputedKey, member.Binding, []);
                    selected[member.Binding] = member.Code;
                }
            }
        }

        var parsed = new Parser().ParseScript(expression + ";");
        foreach (var id in Walk(parsed).OfType<Identifier>()) Include(id.Name, at);
        foreach (var member in Walk(parsed).OfType<MemberExpression>().Where(m => !m.Computed && IsSimplePath(m)))
            Include(Text(member), at);

        var ordered = selected.OrderBy(pair => pair.Key.Start).Select(pair => pair.Value).ToArray();
        var rootObjects = ordered
            .Where(s => !s.StartsWith("var ", StringComparison.Ordinal) && !s.StartsWith("function ", StringComparison.Ordinal) && !s.StartsWith("class ", StringComparison.Ordinal) && s.Contains('='))
            .Select(s => s[..s.IndexOf('=')].Split('.')[0].Trim())
            .Where(s => RootIdentifierPattern.IsMatch(s))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new(rootObjects, string.Join("\n", ordered));
    }

    private Engine Prepare(string expression, Node at, CancellationToken token, bool cacheByBinding = false)
    {
        var bundle = cacheByBinding ? _preparedBundles.GetOrAdd(at, _ => BuildBundle(expression, at)) : BuildBundle(expression, at);
        var engine = new Engine(options => options
            .TimeoutInterval(TimeSpan.FromSeconds(3))
            .LimitMemory(64_000_000)
            .MaxStatements(500_000)
            .LimitRecursion(128)
            .CancellationToken(token));
        engine.Execute("var window=globalThis,self=globalThis; var navigator={userAgent:'Mozilla/5.0'}; var document={documentElement:{},location:{hostname:'www.youtube.com'}};");
        foreach (var root in bundle.RootObjects)
            if (!engine.GetValue(root).IsObject()) engine.Execute("var " + root + "={};");
        if (bundle.Code.Length > 0) engine.Execute(bundle.Code);
        return engine;
    }

    private static bool IsValidResolvedValue(string? value) =>
        !string.IsNullOrEmpty(value) && !value.StartsWith("enhanced_except_", StringComparison.Ordinal);

    private static void Remember(ConcurrentDictionary<string, string> cache, string key, string value)
    {
        if (cache.Count >= 512) cache.Clear();
        cache.TryAdd(key, value);
    }

    public string Resolve(string url, string? cipher, CancellationToken token)
    {
        var args = YouTubeExtractor.Query(cipher ?? "");
        var uri = new Uri(args.GetValueOrDefault("url") ?? url);
        var query = YouTubeExtractor.Query(uri.Query);
        var signature = args.GetValueOrDefault("s");
        var sp = args.GetValueOrDefault("sp") ?? "signature";
        var n = query.GetValueOrDefault("n");
        if (signature == null && n == null) return uri.AbsoluteUri;
        try
        {
            string? cachedSig = null, cachedN = null;
            if ((signature == null || _sCache.TryGetValue(signature, out cachedSig)) &&
                (n == null || _nCache.TryGetValue(n, out cachedN)))
            {
                if (signature != null) query[sp] = cachedSig!;
                if (n != null) query["n"] = cachedN!;
                return YouTubeExtractor.WithQuery(uri, query);
            }

            // New players wrap both transforms in a URL adapter. Rank likely adapters
            // (preferring 3-param default-argument wrappers like yI(a,b="",c="")) and
            // collect only lexical dependencies rather than executing the whole player.
            var modernCandidates = _definitions
                .Where(d => d.Value is IFunction f && f.Params.Count >= 3 && AlrSetPattern.IsMatch(Text(d.Value)))
                .OrderByDescending(d => ((IFunction)d.Value).Params.Count(p => p is AssignmentPattern))
                .ThenByDescending(d => ((IFunction)d.Value).Params.Count == 3)
                .ThenBy(d => d.Value.End - d.Value.Start)
                .Take(4)
                .ToArray();

            string? resolvedSig = null;
            string? resolvedN = null;
            var modernResolved = false;

            foreach (var modern in modernCandidates)
            {
                try
                {
                    var engine = Prepare(modern.Name, modern.Binding, token, cacheByBinding: true);
                    engine.SetValue("fluxUrl", uri.AbsoluteUri).SetValue("fluxSig", signature ?? "").SetValue("fluxSp", sp);
                    engine.Execute($"var fluxResult={modern.Name}(fluxUrl,fluxSp,fluxSig); for(var method of Object.getOwnPropertyNames(Object.getPrototypeOf(fluxResult))){{if(!['constructor','get','set','clone','toString'].includes(method)&&typeof fluxResult[method]==='function')fluxResult[method]();}}");
                    var candidateSig = signature == null ? null : engine.Evaluate("((v)=>v==null?'':decodeURIComponent(v))(fluxResult.get(fluxSp))").AsString();
                    var candidateN = n == null ? null : engine.Evaluate("((v)=>v==null?'':decodeURIComponent(v))(fluxResult.get('n'))").AsString();
                    if ((signature == null || IsValidResolvedValue(candidateSig)) && (n == null || IsValidResolvedValue(candidateN)))
                    {
                        resolvedSig = candidateSig;
                        resolvedN = candidateN;
                        modernResolved = true;
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    token.ThrowIfCancellationRequested();
                }
            }

            if (!modernResolved)
            {
                if (signature != null)
                {
                    if (_sCache.TryGetValue(signature, out var legacySig))
                    {
                        resolvedSig = legacySig;
                    }
                    else
                    {
                        var function = _definitions.FirstOrDefault(d => d.Value is FunctionExpression && Text(d.Value).Contains(".split(\"\")") && Text(d.Value).Contains(".join(\"\")"));
                        if (function == null) throw Unsupported();
                        var engine = Prepare(function.Name, function.Binding, token, cacheByBinding: true);
                        resolvedSig = engine.Invoke(function.Name, signature).AsString();
                    }
                }
                if (n != null)
                {
                    if (_nCache.TryGetValue(n, out var legacyN))
                    {
                        resolvedN = legacyN;
                    }
                    else
                    {
                        var match = Regex.Match(_source, "\\.get\\(\\s*[\"']n[\"']\\s*\\)[\\s\\S]{0,180}?=\\s*(?<fn>[\\w$]+(?:\\[\\d+\\])?)\\(\\w+\\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                        if (!match.Success) throw Unsupported();
                        var at = _definitions.Where(d => d.Binding.Start <= match.Index && d.Binding.End >= match.Index).OrderBy(d => d.Binding.End - d.Binding.Start).FirstOrDefault();
                        var expression = match.Groups["fn"].Value;
                        var engine = Prepare(expression, at?.Binding ?? _root, token);
                        engine.SetValue("fluxN", n);
                        resolvedN = engine.Evaluate(expression + "(fluxN)").AsString();
                    }
                }
            }

            if (signature != null)
            {
                if (!IsValidResolvedValue(resolvedSig)) throw Unsupported();
                query[sp] = resolvedSig!;
                Remember(_sCache, signature, resolvedSig!);
            }
            if (n != null)
            {
                if (!IsValidResolvedValue(resolvedN)) throw Unsupported();
                query["n"] = resolvedN!;
                Remember(_nCache, n, resolvedN!);
            }
            return YouTubeExtractor.WithQuery(uri, query);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { token.ThrowIfCancellationRequested(); throw Unsupported(); }
    }
}
