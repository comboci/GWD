using System.Diagnostics;
using System.Drawing.Imaging;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

// Independent utility; its preview does not borrow the selected project or
// alter any deployment workflow. The existing mutation gate owns Start/Stop.
internal sealed class WebsitePortalForm : UtilityWorkspaceForm
{
    private readonly WebsitePortalService _portal;
    private readonly IisLiveInventory _inventory;
    private readonly UtilityMutation _mutate;
    private readonly Func<WebsitePortalService.Move, string> _profileImpact;
    private readonly Button _refresh = UtilityWindowUi.Action("Scan / Refresh", "refresh");
    private readonly Button _recovery = UtilityWindowUi.Action("Recovery evidence", "log");
    private readonly Button _start = UtilityWindowUi.Action("Start", "run", primary: true);
    private readonly Button _stop = UtilityWindowUi.Action("Stop portal", "stop");
    private readonly Button _logo = UtilityWindowUi.Action("Choose logo PNG...", "folder");
    private readonly Button _open = UtilityWindowUi.Action("Open portal", "server");
    private readonly Label _logoStatus = new() { AutoSize = true, Padding = new Padding(6, 8, 0, 0) };
    private readonly DataGridView _sites = UtilityWindowUi.Grid("IIS website", "Observed state", "HTTP(S) bindings");
    private readonly TextBox _review = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        WordWrap = true, AccessibleName = "Website Portal plan and operation details"
    };
    private readonly IDisposable _fastConsumer;
    private IisLiveInventory.Observation? _observed;
    private byte[]? _logoBytes;
    private bool _canStart;
    private bool _canStop;
    private bool _canOpen;
    internal event Func<IisUtilityManagementEngine.Change, Task>? VerifiedHttpBindingEdited;

    internal WebsitePortalForm(CommandRunner runner, string appRoot, IisLiveInventory inventory,
        Func<bool> canMutate, UtilityMutation mutate, Func<WebsitePortalService.Move, string> profileImpact)
        : base("Website Portal", "Static NSP application directory · local IIS · http://localhost/", "server", canMutate)
    {
        _portal = new(runner, appRoot);
        _inventory = inventory;
        _mutate = mutate;
        _profileImpact = profileImpact;
        _fastConsumer = inventory.FastConsumer();
        Disposed += (_, _) => _fastConsumer.Dispose();

        var toolbar = UtilityWindowUi.Toolbar();
        _logoStatus.Text = "NSP wordmark (or existing logo)";
        toolbar.Controls.AddRange([_refresh, _start, _stop, _recovery, _logo, _open, CancelWork, _logoStatus]);
        var top = UtilityWindowUi.Stack(2);
        top.AutoSize = true;
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        top.Controls.Add(toolbar, 0, 0);
        top.Controls.Add(Mode, 0, 1);
        LayoutRoot.Controls.Add(top, 0, 1);
        _sites.MultiSelect = false;
        _sites.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        body.Controls.Add(new Label
        {
            AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
            Text = "Start creates or starts the dedicated portal. A port 80 relocation is shown for approval before any IIS changes. Stop keeps the portal files and its binding."
        }, 0, 0);
        body.Controls.Add(_sites, 0, 1);
        body.Controls.Add(_review, 0, 2);
        LayoutRoot.Controls.Add(body, 0, 2);
        _refresh.Click += async (_, _) => await RefreshAsync();
        _recovery.Click += async (_, _) => await InspectRecoveryAsync();
        _start.Click += async (_, _) => await StartAsync();
        _stop.Click += async (_, _) => await StopAsync();
        _logo.Click += (_, _) => ChooseLogo();
        _open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(WebsitePortalService.Address) { UseShellExecute = true }); }
            catch (Exception ex) { SetStatus(SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error); }
        };
        Shown += async (_, _) => await RefreshAsync();
        GwdUi.StyleTree(this);
        RefreshState();
    }

    protected override UtilityReadiness Readiness => _observed is { Fresh: true }
        ? UtilityReadiness.IisLoaded : UtilityReadiness.IisNotScanned;

    protected override void RefreshCommands()
    {
        _refresh.Enabled = !Busy;
        _start.Enabled = MayMutate && _canStart;
        _recovery.Enabled = !Busy;
        _stop.Enabled = MayMutate && _canStop;
        _logo.Enabled = !Busy;
        _open.Enabled = !Busy && _canOpen;
    }

    private void ChooseLogo()
    {
        if (Busy || ClosingOrDisposed) return;
        using var pick = new OpenFileDialog
        {
            Title = "Select the NSP/company logo (PNG)",
            Filter = "PNG image (*.png)|*.png", CheckFileExists = true, Multiselect = false
        };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var info = new FileInfo(pick.FileName);
            if (info.Length is <= 0 or > 2 * 1024 * 1024) throw new IOException("Choose a PNG under 2 MB.");
            using var input = File.OpenRead(info.FullName);
            using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true);
            if (image.RawFormat.Guid != ImageFormat.Png.Guid || image.Width is < 1 or > 2048 || image.Height is < 1 or > 2048)
                throw new IOException("Choose a genuine PNG, at most 2048 × 2048 pixels.");
            using var clean = new Bitmap(image);
            using var output = new MemoryStream();
            clean.Save(output, ImageFormat.Png);
            if (output.Length > 4 * 1024 * 1024) throw new IOException("Re-encoded logo exceeds 4 MB.");
            _logoBytes = output.ToArray();
            _logoStatus.Text = "Logo selected — installed on next confirmed Start";
            SetStatus("Logo selected; no server files changed.");
        }
        catch (Exception ex) { SetStatus(SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error); }
    }

    private void RenderInventory(IisLiveInventory.Observation observation)
    {
        _observed = observation;
        _sites.SuspendLayout();
        try
        {
            _sites.Rows.Clear();
            foreach (var site in observation.Sites.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
                _sites.Rows.Add(site.Name, site.State, site.Bindings);
            _sites.CurrentCell = null;
            _sites.ClearSelection();
        }
        finally { _sites.ResumeLayout(); }
    }

    private async Task RefreshAsync(bool preserveOperationDetail = false)
    {
        if (Busy || ClosingOrDisposed) return;
        var complete = await WorkAsync("Reading current IIS inventory", async ct =>
        {
            var observation = await _inventory.ReadAsync(ct, force: true);
            if (ClosingOrDisposed) return;
            RenderInventory(observation);
            try
            {
                var plan = await Task.Run(() => _portal.Prepare(observation), ct);
                _canStart = true;
                _canStop = plan.Existing is { SiteId: > 0 };
                _canOpen = _canStop && observation.Sites.Any(x =>
                    x.Name.Equals(WebsitePortalService.SiteName, StringComparison.OrdinalIgnoreCase) && x.State == "Started");
                if (!preserveOperationDetail)
                    _review.Text = plan.Description + "\r\n\r\nOnly confirmed Start performs changes.";
                if (!preserveOperationDetail) SetStatus("IIS inventory read. Review the portal plan.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _canStart = false;
                _canStop = false;
                _canOpen = false;
                _review.Text = SecretRedactor.Redact(ex.Message);
                if (!preserveOperationDetail) SetStatus("Portal plan is blocked; review details.", GwdUi.Feedback.Warning);
            }
        });
        if (!complete && !ClosingOrDisposed)
        {
            _observed = null;
            _canStart = false;
            _canStop = false;
            _canOpen = false;
            if (!preserveOperationDetail) _review.Text = "Current IIS inventory unavailable.";
        }
        RefreshState();
    }

    private async Task InspectRecoveryAsync()
    {
        if (Busy || ClosingOrDisposed) return;
        await WorkAsync("Reading recovery evidence (read-only)", async ct =>
        {
            var observation = await _inventory.ReadAsync(ct, force: true);
            var detail = await Task.Run(() => _portal.InspectRecoveryEvidence(observation), ct);
            if (ClosingOrDisposed) return;
            _review.Text = detail;
            SetStatus("Recovery evidence read only. Select Scan / Refresh to review a Start plan.");
        });
    }

    private async Task StartAsync()
    {
        if (!MayMutate || !_canStart || ClosingOrDisposed) return;
        WebsitePortalService.Plan? plan = null;
        string? description = null;
        var ready = await WorkAsync("Reviewing port 80 and website ownership", async ct =>
        {
            var observation = await _inventory.ReadAsync(ct, force: true);
            if (ClosingOrDisposed) return;
            RenderInventory(observation);
            var proposed = await Task.Run(() => _portal.Prepare(observation), ct);
            plan = proposed;
            var profiles = proposed.Relocation is { } move
                ? await Task.Run(() => _profileImpact(move), ct) : "";
            description = proposed.Description + profiles +
                "\r\n\r\nAnyone already able to reach server port 80 can read this static catalog. Use it on the trusted LAN; no firewall rules or application authentication are changed.";
            _review.Text = description;
        });
        if (!ready || plan is null || description is null || ClosingOrDisposed || !MayMutate) return;
        var approved = plan;
        if (MessageBox.Show(this, description + "\r\n\r\nApply this exact plan?",
            "Confirm Website Portal Start", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            SetStatus("Start cancelled; IIS and project files unchanged.");
            return;
        }

        WebsitePortalService.StartResult? result = null;
        var logo = _logoBytes?.ToArray();
        var complete = await WorkAsync("Starting Website Portal", async ct =>
        {
            await _mutate(async token =>
            {
                result = await Task.Run(() => _portal.StartAsync(approved, logo, token), token);
            }, ct, operationOwnsLease: false);
            if (result is null) throw new IOException("Portal operation did not return verification.");
            SetStatus(result.Detail, GwdUi.Feedback.Success);
            _review.Text = result.Detail + "\r\n\r\n" + description +
                "\r\n\r\nThe public catalog continues updating while GWD is running; after exit the last inventory stays visible with its timestamp.";
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        _inventory.RequestRefresh();
        if (complete && result is not null)
        {
            _logoBytes = null;
            _logoStatus.Text = "Logo / portal assets installed";
            _canStop = true;
            _canOpen = true;
            if (result.MovedBinding is { } change && VerifiedHttpBindingEdited is { } updateProfile)
            {
                try { await updateProfile(change); }
                catch (Exception ex) { SetStatus("Portal started; profile synchronization not verified: " + SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Warning); }
            }
        }
        else
        {
            _review.Text = "Portal Start did not verify. Read the exact operation error and session log. Use Recovery evidence for missing journals. If the native configuration transaction began, inspect the retained receipt and backup before retrying.";
        }
        if (!ClosingOrDisposed) await RefreshAsync(preserveOperationDetail: true);
    }

    private async Task StopAsync()
    {
        if (!MayMutate || !_canStop || ClosingOrDisposed) return;
        if (MessageBox.Show(this, "Stop only the owned Website Portal and disable its autostart? Port 80 stays reserved by its IIS binding; other websites and their new ports remain unchanged.",
            "Confirm Stop Website Portal", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var complete = await WorkAsync("Stopping Website Portal", async ct =>
        {
            await _mutate(token => Task.Run(() => _portal.StopAsync(token), token), ct, operationOwnsLease: false);
            _review.Text = "Portal stopped. Its IIS binding and static content are retained; other websites were not changed.";
            SetStatus("Portal stopped.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (!complete && !ClosingOrDisposed) _review.Text = "Stop did not verify; inspect the current IIS state and session log.";
        _inventory.RequestRefresh();
        if (!ClosingOrDisposed) await RefreshAsync(preserveOperationDetail: true);
    }
}
