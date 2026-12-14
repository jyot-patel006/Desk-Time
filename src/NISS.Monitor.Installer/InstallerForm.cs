using System.Drawing;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows.Forms;

namespace NISS.Monitor.Installer;

/// <summary>
/// The setup window. The employee picks their own name from a dropdown (fetched from the server over the pinned
/// certificate) and clicks Install; all progress is shown here, nothing in a console. Enrollment is bound to the
/// chosen employee via the self-service site key baked into this installer.
/// </summary>
internal sealed class InstallerForm : Form
{
    private readonly Options _o;
    private readonly InstallLog _log;

    private readonly Label _title = new();
    private readonly Label _subtitle = new();
    private readonly Label _pickLabel = new();
    private readonly ComboBox _employees = new();
    private readonly Label _status = new();
    private readonly Button _install = new();
    private readonly Button _retry = new();
    private readonly Button _close = new();
    private readonly ProgressBar _bar = new();
    private readonly TextBox _logView = new();

    /// <summary>Process exit code: 0 on a successful install, 1 otherwise.</summary>
    public int ExitCode { get; private set; } = 1;

    public InstallerForm(Options o, InstallLog log)
    {
        _o = o;
        _log = log;
        BuildUi();
    }

    private void BuildUi()
    {
        Text = $"{Program.ProductName} Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(560, 430);
        Font = new Font("Segoe UI", 9F);
        BackColor = Color.White;

        _title.Text = $"Set up {Program.ProductName} on this PC";
        _title.Font = new Font("Segoe UI Semibold", 15F, FontStyle.Bold);
        _title.AutoSize = true;
        _title.Location = new Point(24, 22);

        _subtitle.Text = "Find your name in the list and click Install. This PC will then be monitored under your name.\nIf your name is not listed, ask your administrator.";
        _subtitle.AutoSize = false;
        _subtitle.Size = new Size(512, 44);
        _subtitle.ForeColor = Color.FromArgb(90, 90, 95);
        _subtitle.Location = new Point(24, 58);

        _pickLabel.Text = "Your name";
        _pickLabel.AutoSize = true;
        _pickLabel.Location = new Point(24, 118);

        _employees.DropDownStyle = ComboBoxStyle.DropDownList;
        _employees.Location = new Point(24, 140);
        _employees.Size = new Size(512, 28);
        _employees.Enabled = false;
        _employees.SelectedIndexChanged += (_, _) => _install.Enabled = _employees.SelectedItem is EmployeeItem;

        _status.AutoSize = false;
        _status.Size = new Size(512, 20);
        _status.ForeColor = Color.FromArgb(90, 90, 95);
        _status.Location = new Point(24, 174);
        _status.Text = "Loading employees…";

        _bar.Location = new Point(24, 200);
        _bar.Size = new Size(512, 14);
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Visible = false;

        _logView.Multiline = true;
        _logView.ReadOnly = true;
        _logView.ScrollBars = ScrollBars.Vertical;
        _logView.BackColor = Color.FromArgb(248, 248, 250);
        _logView.Font = new Font("Consolas", 8.5F);
        _logView.Location = new Point(24, 224);
        _logView.Size = new Size(512, 140);
        _logView.Visible = false;
        _logView.TabStop = false;

        _install.Text = "Install";
        _install.Size = new Size(110, 34);
        _install.Location = new Point(426, 380);
        _install.Enabled = false;
        _install.Click += async (_, _) => await RunInstallAsync().ConfigureAwait(true);

        _retry.Text = "Retry";
        _retry.Size = new Size(110, 34);
        _retry.Location = new Point(306, 380);
        _retry.Visible = false;
        _retry.Click += async (_, _) => await LoadEmployeesAsync().ConfigureAwait(true);

        _close.Text = "Cancel";
        _close.Size = new Size(110, 34);
        _close.Location = new Point(24, 380);
        _close.Click += (_, _) => Close();

        Controls.AddRange([_title, _subtitle, _pickLabel, _employees, _status, _bar, _logView, _install, _retry, _close]);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await LoadEmployeesAsync().ConfigureAwait(true);
    }

    private async Task LoadEmployeesAsync()
    {
        _retry.Visible = false;
        _employees.Enabled = false;
        _install.Enabled = false;
        _employees.Items.Clear();
        _status.ForeColor = Color.FromArgb(90, 90, 95);
        _status.Text = "Loading employees…";
        try
        {
            var items = await FetchEmployeesAsync().ConfigureAwait(true);
            if (items.Count == 0)
            {
                _status.Text = "No employees are waiting to be set up. Ask your administrator to add you first.";
                _retry.Visible = true;
                return;
            }
            foreach (var it in items) _employees.Items.Add(it);
            _employees.Enabled = true;
            _status.Text = $"{items.Count} name(s) available. Select yours.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException
            or System.Security.Authentication.AuthenticationException or InvalidOperationException)
        {
            _log.Write("Employee list fetch failed: " + ex);
            _status.ForeColor = Color.FromArgb(176, 0, 32);
            _status.Text = "Could not reach the server. Check the connection and try again.";
            _retry.Visible = true;
        }
    }

    private async Task<List<EmployeeItem>> FetchEmployeesAsync()
    {
        using var http = MakePinnedClient(_o.Thumbprint);
        using var req = new HttpRequestMessage(HttpMethod.Get, _o.Server!.TrimEnd('/') + "/api/v1/enrollment/self/employees");
        req.Headers.TryAddWithoutValidation("X-Enroll-Key", _o.SiteKey);
        using var resp = await http.SendAsync(req).ConfigureAwait(true);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"The server returned HTTP {(int)resp.StatusCode}.");
        await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(true);
        using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(true);

        var list = new List<EmployeeItem>();
        if (doc.RootElement.TryGetProperty("employees", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                var id = Str(el, "employeeId", "EmployeeId");
                if (string.IsNullOrEmpty(id)) continue;
                var name = Str(el, "fullName", "FullName") ?? "(unnamed)";
                var code = Str(el, "employeeCode", "EmployeeCode");
                var dept = Str(el, "department", "Department");
                var display = name + (string.IsNullOrEmpty(code) ? "" : $"  ({code})") + (string.IsNullOrEmpty(dept) ? "" : $"  – {dept}");
                list.Add(new EmployeeItem(id!, display));
            }
        }
        return list;
    }

    private static string? Str(JsonElement el, string camel, string pascal)
    {
        if (el.TryGetProperty(camel, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        if (el.TryGetProperty(pascal, out var w) && w.ValueKind == JsonValueKind.String) return w.GetString();
        return null;
    }

    /// <summary>HTTPS client that trusts exactly the pinned self-signed certificate (same rule the agent uses).</summary>
    private static HttpClient MakePinnedClient(string? thumbprint)
    {
        var handler = new HttpClientHandler();
        if (!string.IsNullOrWhiteSpace(thumbprint))
        {
            var pin = new string(thumbprint.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                var sha256 = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
                return string.Equals(pin, sha256, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pin, cert.Thumbprint, StringComparison.OrdinalIgnoreCase);
            };
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private async Task RunInstallAsync()
    {
        if (_employees.SelectedItem is not EmployeeItem chosen) return;
        _o.EmployeeId = chosen.Id;

        // Switch to progress view.
        _employees.Enabled = false;
        _install.Enabled = false;
        _retry.Visible = false;
        _close.Enabled = false;
        _status.ForeColor = Color.FromArgb(90, 90, 95);
        _status.Text = $"Setting up for {chosen}…";
        _logView.Visible = true;
        _bar.Visible = true;

        var reporter = new GuiReporter(this);
        var steps = new Steps(_o, _log, reporter);
        _bar.Maximum = steps.StepCount;
        _bar.Value = 0;

        StepResult result;
        try
        {
            result = await Task.Run(() => steps.Install(repair: false)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            _log.Write("FATAL " + ex);
            result = new StepResult(false, "Setup failed: " + ex.Message + "\nSee " + _log.Path);
        }

        _bar.Visible = false;
        _close.Enabled = true;
        _close.Text = "Close";
        ExitCode = result.Success ? 0 : 1;
        _status.ForeColor = result.Success ? Color.FromArgb(21, 128, 61) : Color.FromArgb(176, 0, 32);
        _status.Text = result.Success ? "Setup complete. You can close this window." : "Setup did not finish – see the details above.";
        AppendLine(result.Success ? "\r\n✓ " + result.Summary.Replace("\n", "\r\n") : "\r\n✗ " + result.Summary.Replace("\n", "\r\n"));
    }

    /// <summary>Thread-safe append from the install worker (called by <see cref="GuiReporter"/>).</summary>
    public void ReportLine(string line, int? step)
    {
        if (!IsHandleCreated) return;
        BeginInvoke(() =>
        {
            AppendLine(line);
            if (step is { } s && s <= _bar.Maximum) _bar.Value = s;
        });
    }

    private void AppendLine(string line) => _logView.AppendText(line + "\r\n");
}

/// <summary>One selectable employee; <see cref="ToString"/> is what the dropdown shows.</summary>
internal sealed record EmployeeItem(string Id, string Display)
{
    public override string ToString() => Display;
}

/// <summary>Routes install steps into the window, marshalling to the UI thread.</summary>
internal sealed class GuiReporter(InstallerForm form) : IInstallReporter
{
    public void StepStart(int n, int total, string title) => form.ReportLine($"[{n}/{total}] {title} …", n);
    public void StepOk(string? detail) => form.ReportLine("      OK" + (string.IsNullOrEmpty(detail) ? "" : $"  ({detail})"), null);
    public void StepFailed(string title, string message, bool fatal) => form.ReportLine($"      {(fatal ? "FAILED" : "warning")}: {message}", null);
}
