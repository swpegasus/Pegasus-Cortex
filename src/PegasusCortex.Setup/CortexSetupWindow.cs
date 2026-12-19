using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;
using Pegasus.Cortex.Product;

namespace Pegasus.Cortex.Setup;

internal sealed class CortexSetupWindow : Form
{
    private readonly TextBox _package = new() { Dock = DockStyle.Fill, AccessibleName = "Extracted product folder" };
    private readonly TextBox _program = new() { Dock = DockStyle.Fill, AccessibleName = "Program folder" };
    private readonly TextBox _data = new() { Dock = DockStyle.Fill, AccessibleName = "Data folder" };
    private readonly Button _browse = new() { Text = "Browse...", AutoSize = true };
    private readonly Button _install = new() { Text = "Install or update", AutoSize = true };
    private readonly Button _service = new() { Text = "Install execution service", AutoSize = true };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = false };
    private string? _registeredProgram;
    private int _lastExitCode;
    private bool _running;

    internal static int Run()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            throw new InvalidOperationException("Cortex Setup requires an interactive Windows desktop.");

        // Keep the console executable so PowerShell can wait for explicit commands.
        // A console allocated solely for a double-click has no CLI output to retain.
        if (GetConsoleProcessList(new uint[2], 2) == 1) _ = FreeConsole();

        var exitCode = 0;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using var form = new CortexSetupWindow();
                Application.Run(form);
                exitCode = form._lastExitCode;
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return exitCode;
    }

    internal CortexSetupWindow()
    {
        Text = "Pegasus Cortex Setup";
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(690, 285);
        MinimumSize = new Size(470, 310);
        StartPosition = FormStartPosition.CenterScreen;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(16), ColumnCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (var row = 0; row < 4; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        AddField(layout, 0, "Extracted product folder", _package, _browse);
        AddField(layout, 1, "Program folder", _program);
        AddField(layout, 2, "Data folder", _data);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        actions.Controls.AddRange([_install, _service, close]);
        layout.Controls.Add(actions, 0, 3);
        layout.SetColumnSpan(actions, 3);
        layout.Controls.Add(_status, 0, 4);
        layout.SetColumnSpan(_status, 3);
        Controls.Add(layout);
        CancelButton = close;

        _program.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            CortexProductIdentity.CompanyDirectory, CortexProductIdentity.ProductDirectory);
        _data.Text = CortexDataLocation.DefaultDataRoot();
        RefreshRegistration();

        var executableFolder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var packageFolder = new[] { executableFolder, Directory.GetParent(executableFolder)?.FullName }
            .FirstOrDefault(folder => folder is not null &&
                !string.Equals(folder, _registeredProgram, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(folder, "package-manifest.json")) &&
                File.Exists(Path.Combine(folder, "package-manifest.p7s")));
        if (packageFolder is not null) _package.Text = packageFolder;

        _status.Text = _registeredProgram is null
            ? "Select the extracted product folder, then install Cortex."
            : "Cortex is registered. Select a signed package to install or update, or install the execution service.";
        _browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Select the extracted Cortex product folder", UseDescriptionForTitle = true };
            if (Directory.Exists(_package.Text)) dialog.SelectedPath = _package.Text;
            if (dialog.ShowDialog(this) == DialogResult.OK) _package.Text = dialog.SelectedPath;
        };
        _package.TextChanged += (_, _) => RefreshButtons();
        _install.Click += async (_, _) => await ExecuteAsync(installService: false);
        _service.Click += async (_, _) => await ExecuteAsync(installService: true);
        FormClosing += (_, e) =>
        {
            if (_running) e.Cancel = true;
        };
        RefreshButtons();
    }

    private static void AddField(TableLayoutPanel layout, int row, string label, TextBox field, Button? action = null)
    {
        layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        layout.Controls.Add(field, 1, row);
        if (action is null) layout.SetColumnSpan(field, 2);
        else layout.Controls.Add(action, 2, row);
    }

    private void RefreshRegistration()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(CortexDataLocation.RegistryKeyPath, writable: false);
        _registeredProgram = key?.GetValue(CortexDataLocation.InstallLocationValueName, null,
            RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var registeredData = key?.GetValue(CortexDataLocation.DataLocationValueName, null,
            RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (_registeredProgram is not null) _program.Text = _registeredProgram;
        if (registeredData is not null) _data.Text = registeredData;
        _program.ReadOnly = _registeredProgram is not null;
        _data.ReadOnly = _registeredProgram is not null;
    }

    private void RefreshButtons()
    {
        _install.Enabled = !_running && !string.IsNullOrWhiteSpace(_package.Text);
        _service.Enabled = !_running && _registeredProgram is not null;
        _browse.Enabled = !_running;
    }

    private async Task ExecuteAsync(bool installService)
    {
        if (_running) return;
        _running = true;
        RefreshButtons();
        try
        {
            var program = GetAbsoluteFolder(_program.Text);
            var setup = installService
                ? ResolveInstalledSetup(program)
                : Path.Combine(AppContext.BaseDirectory, "PegasusCortex.Setup.exe");
            setup = CortexCodexFileUpdate.RequireTarget(setup, "PegasusCortex.Setup.exe");
            if (!File.Exists(setup)) throw new FileNotFoundException("The selected Cortex Setup executable is unavailable.");
            if (installService) CortexPrivilegedCodePath.RequireProtectedImage(program, setup);

            var operation = new ProcessStartInfo(setup) { UseShellExecute = true, Verb = "runas" };
            if (installService)
            {
                operation.ArgumentList.Add("install-execution-service");
            }
            else
            {
                operation.ArgumentList.Add("install-package");
                operation.ArgumentList.Add(CortexSignedProductPackageVerifier.RequireOrdinaryRoot(GetAbsoluteFolder(_package.Text)));
                if (_registeredProgram is null)
                {
                    operation.ArgumentList.Add("--data-root");
                    operation.ArgumentList.Add(GetAbsoluteFolder(_data.Text));
                }
            }
            operation.ArgumentList.Add("--install-root");
            operation.ArgumentList.Add(program);
            _status.Text = "Waiting for Windows approval and Setup completion...";
            using var child = Process.Start(operation) ?? throw new InvalidOperationException("Windows did not start Cortex Setup.");
            await child.WaitForExitAsync();
            _lastExitCode = child.ExitCode;
            RefreshRegistration();
            _status.Text = _lastExitCode == 0
                ? (installService
                    ? "Execution service installed. Use Cortex Settings to start it when needed."
                    : "Cortex is installed. Start it from the Windows Start menu.")
                : $"Setup stopped with exit code {_lastExitCode}. See the Setup output or {Path.Combine(_data.Text, "install", "logs")}.";
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            _lastExitCode = 1223;
            _status.Text = "Windows approval was canceled.";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                           IOException or UnauthorizedAccessException or Win32Exception)
        {
            _lastExitCode = 1;
            _status.Text = exception.Message;
        }
        finally
        {
            _running = false;
            RefreshButtons();
        }
    }

    private static string ResolveInstalledSetup(string program)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new InvalidOperationException("Windows could not identify the current user.");
        var layout = CortexProductLayout.ForInstallRoot(program, owner);
        CortexProductStateProvisioner.RequireInstallReceiptBoundary(layout);
        CortexUserSessionStartup.RequireOwnedFile(layout.DataRoot, layout.ActiveCatalogPath, 4 * 1024 * 1024);
        var catalog = CortexProductCatalogV1.ReadExact(layout.ActiveCatalogPath);
        return CortexWindowsProductRegistration.ResolveRole(layout, catalog, "setup");
    }

    private static string GetAbsoluteFolder(string value)
    {
        var folder = value.Trim();
        if (!Path.IsPathFullyQualified(folder))
            throw new ArgumentException("Use a full folder path, such as C:\\Program Files\\Pegasus\\Cortex.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();
}
