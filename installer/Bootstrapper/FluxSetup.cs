using System;
using System.Threading;
using System.Windows.Forms;
using WixToolset.BootstrapperApplicationApi;

internal sealed class FluxSetup : BootstrapperApplication
{
    private readonly ManualResetEvent finished = new ManualResetEvent(false);
    private IBootstrapperCommand command;
    private string newerVersion;
    private bool downgrade;
    private int result;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [MTAThread]
    private static void Main() => ManagedBootstrapperApplication.Run(new FluxSetup());

    protected override void OnCreate(CreateEventArgs args)
    {
        base.OnCreate(args);
        command = args.Command;
    }

    protected override void Run()
    {
        var version = engine.GetVariableVersion("WixBundleVersion");
        var interactive = command.Display == Display.Full;
        var install = command.Action == LaunchAction.Install || command.Action == LaunchAction.Modify;

        DetectRelatedBundle += (_, e) =>
        {
            if (e.RelationType == RelationType.Upgrade && engine.CompareVersions(e.Version, version) > 0)
                newerVersion = e.Version;
        };
        DetectRelatedMsiPackage += (_, e) =>
        {
            if (engine.CompareVersions(e.Version, version) > 0)
                newerVersion = e.Version;
        };
        DetectComplete += (_, e) =>
        {
            if (e.Status < 0) { Finish(e.Status); return; }
            if (install && newerVersion != null)
            {
                if (!interactive) { Finish(1638); return; }
                var answer = MessageBox.Show(
                    $"Flux {newerVersion} is installed. Replace it with older version {version}?\n\n" +
                    "Older versions may not support newer settings or download history. Back up your data first.",
                    "Downgrade Flux", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes) { Finish(1602); return; }
                downgrade = true;
            }
            engine.Plan(install ? LaunchAction.Install : command.Action);
        };
        PlanRelatedBundleType += (_, e) =>
        {
            // Burn normally stops before opening the MSI for an older bundle.
            if (downgrade && e.Type == RelatedBundlePlanType.Downgrade)
                e.Type = RelatedBundlePlanType.Upgrade;
        };
        PlanPackageBegin += (_, e) =>
        {
            if (install && (downgrade || interactive))
                e.State = RequestState.ForcePresent;
        };
        PlanMsiPackage += (_, e) =>
        {
            if (interactive && install)
            {
                e.UiLevel = INSTALLUILEVEL.Full;
                e.DisableExternalUiHandler = true;
            }
        };
        PlanComplete += (_, e) =>
        {
            if (e.Status < 0) Finish(e.Status);
            else engine.Apply(GetDesktopWindow());
        };
        ApplyComplete += (_, e) => Finish(e.Status == 0 && e.Restart == ApplyRestart.RestartRequired ? 3010 : e.Status);

        engine.Detect();
        finished.WaitOne();
        if (result < 0 && interactive && result != unchecked((int)0x80070642))
            MessageBox.Show($"Flux setup failed (0x{result:X8}).\nLog: {engine.GetVariableString("WixBundleLog")}",
                "Flux Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        engine.Quit(result);
    }

    private void Finish(int status)
    {
        result = status;
        finished.Set();
    }
}
