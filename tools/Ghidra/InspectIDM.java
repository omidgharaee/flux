// Inspect a few native-code cross-references for a locally installed download manager.
// The analysis is read-only; this script does not modify the inspected executable.
import ghidra.app.script.GhidraScript;
import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.program.model.address.Address;
import ghidra.program.model.listing.Function;
import ghidra.program.model.mem.Memory;
import ghidra.program.model.symbol.Reference;
import ghidra.program.model.symbol.ReferenceIterator;
import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;

public class InspectIDM extends GhidraScript {
    private final Map<String, Function> functions = new LinkedHashMap<>();

    private void collect(Address target, String marker, int depth) throws Exception {
        if (depth > 1) return;
        ReferenceIterator references = currentProgram.getReferenceManager().getReferencesTo(target);
        int count = 0;
        while (references.hasNext() && count++ < 30) {
            Reference reference = references.next();
            Function function = currentProgram.getFunctionManager().getFunctionContaining(reference.getFromAddress());
            if (function != null) {
                String key = function.getEntryPoint().toString();
                if (!functions.containsKey(key)) {
                    functions.put(key, function);
                    println("XREF marker=" + marker + " function=" + function.getName() + " address=" + key);
                }
            } else if (depth == 0) collect(reference.getFromAddress(), marker, depth + 1);
        }
    }

    @Override public void run() throws Exception {
        Memory memory = currentProgram.getMemory();
        String[] markers = { "Range:", "Content-Range", "Accept-Ranges", "Keep-Alive", "HTTP/1.1" };
        for (String marker : markers) {
            for (int kind = 0; kind < 2; kind++) {
                byte[] bytes = kind == 0 ? marker.getBytes(StandardCharsets.US_ASCII) : marker.getBytes(StandardCharsets.UTF_16LE);
                Address next = memory.getMinAddress();
                for (int i = 0; i < 12 && next != null; i++) {
                    Address found = memory.findBytes(next, bytes, null, true, monitor);
                    if (found == null) break;
                    collect(found, marker, 0);
                    next = found.next();
                }
            }
        }
        DecompInterface decompiler = new DecompInterface();
        decompiler.openProgram(currentProgram);
        int count = 0;
        for (Function function : functions.values()) {
            if (count++ >= 8) break;
            DecompileResults result = decompiler.decompileFunction(function, 45, monitor);
            if (result.decompileCompleted() && result.getDecompiledFunction() != null) {
                String code = result.getDecompiledFunction().getC();
                println("DECOMPILED function=" + function.getName() + " address=" + function.getEntryPoint() + " characters=" + code.length());
                println(code.substring(0, Math.min(code.length(), 5000)));
            } else println("DECOMPILER_TIMEOUT function=" + function.getName());
        }
        println("SUMMARY functions_with_references=" + functions.size());
        decompiler.dispose();
    }
}
