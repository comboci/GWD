using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private readonly ToolStripMenuItem _createDatabase = new("Create database...");
    private readonly ToolStripMenuItem _attachDatabase = new("Attach files...");
    private readonly ToolStripMenuItem _detachDatabase = new("Detach...");
    private readonly ToolStripMenuItem _dropDatabase = new("Drop database...");
    private readonly ToolStripMenuItem _moveDatabase = new("Move files...");
    private readonly ToolStripMenuItem _restoreExisting = new("Restore over existing database...");

    private void WireLifecycleCommands()
    {
        _createDatabase.Click += async (_, _) => await LifecycleClickAsync(CreateDatabaseAsync);
        _attachDatabase.Click += async (_, _) => await LifecycleClickAsync(AttachDatabaseAsync);
        _detachDatabase.Click += async (_, _) => await LifecycleClickAsync(() => DetachOrDropAsync(false));
        _dropDatabase.Click += async (_, _) => await LifecycleClickAsync(() => DetachOrDropAsync(true));
        _moveDatabase.Click += async (_, _) => await LifecycleClickAsync(MoveDatabaseAsync);
        _restoreExisting.Click += async (_, _) => await LifecycleClickAsync(RestoreExistingDatabaseAsync);
    }

    private async Task LifecycleClickAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex)
        {
            var message = SecretRedactor.Redact(ex.Message);
            SetStatus(message, GwdUi.Feedback.Error);
            if (!ClosingOrDisposed) MessageBox.Show(this, message, "SQL utility", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void RefreshLifecycleCommands()
    {
        var local = MayMutate && _session is not null && IsVerifiedLocal();
        var target = ActiveDatabase;
        _createDatabase.Enabled = _attachDatabase.Enabled = local;
        _detachDatabase.Enabled = _dropDatabase.Enabled = _moveDatabase.Enabled = _restoreExisting.Enabled =
            local && target is { Id: > 4, State: "ONLINE", Accessible: true, ReadOnly: false };
    }

    private string? AskLifecycleName(string title, string initial, string description = "Enter an unused name for the new user database.")
    {
        using var dialog = new GwdForm { Text = title, Width = 560, Height = 190, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var input = new TextBox { Dock = DockStyle.Top, Text = initial };
        var note = new Label { Dock = DockStyle.Top, Height = 48, Text = description, Padding = new Padding(6) };
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var okay = UtilityWindowUi.Action("Continue", "run", primary: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([okay, cancel]); dialog.Controls.Add(bar); dialog.Controls.Add(input); dialog.Controls.Add(note);
        dialog.AcceptButton = okay; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK ? input.Text.Trim() : null;
    }

    private string? PickSafetyBackup()
    {
        using var picker = new SaveFileDialog { Title = "Mandatory new verified safety backup",
            Filter = "Native SQL backup (*.bak)|*.bak", AddExtension = true, DefaultExt = "bak", OverwritePrompt = false,
            FileName = "SQL-Safety-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private bool ReviewLifecycle(string title, string detail, string? requiredName = null)
    {
        using var dialog = new GwdForm { Text = title, Width = 920, Height = 690, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var text = new TextBox { ReadOnly = true, Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill,
            Text = detail, Font = GwdUi.MonoReading };
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var proceed = UtilityWindowUi.Action("Confirm operation", "run", danger: requiredName is not null);
        proceed.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        if (requiredName is not null)
        {
            var input = new TextBox { Width = 240 };
            bar.Controls.Add(UtilityWindowUi.Caption("Type exact database name:"));
            bar.Controls.Add(input);
            proceed.Enabled = false;
            input.TextChanged += (_, _) => proceed.Enabled = input.Text == requiredName;
        }
        bar.Controls.AddRange([proceed, cancel]); dialog.Controls.Add(text); dialog.Controls.Add(bar);
        dialog.AcceptButton = cancel; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        var accepted = dialog.ShowDialog(this) == DialogResult.OK;
        if (accepted) SetWorkPhase("Applying database change");
        return accepted;
    }

    private void ReportLifecycleNotice(string message)
    {
        // Output is advisory here; a log failure cannot change the SQL result.
        try { _runner.Report(message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            InternalDiagnostics.Record(ex, "SQL utility lifecycle diagnostics");
        }
    }

    private async Task RunLifecycleAsync(string operation, string? selectedAfter,
        Func<CancellationToken, Task<SqlUtilityEngine.LifecycleReceipt?>> work)
    {
        if (!MayMutate) return;
        SqlUtilityEngine.LifecycleReceipt? receipt = null;
        var complete = await WorkAsync("Reviewing database change", async ct =>
        {
            // Holds the shared mutation gate across preview, typed confirmation
            // and execution. The SQL session is independent of the project.
            await _mutate(async token => { receipt = await work(token); }, ct, false);
            if (receipt is null) { SetStatus("No lifecycle operation performed."); return; }
            var detail = receipt.Detail + (receipt.SafetyBackup is null ? "" : "\r\nSafety backup: " + receipt.SafetyBackup);
            ReportLifecycleNotice("[SQL UTILITY] " + operation + ": " + detail);
            SetStatus(receipt.Detail, GwdUi.Feedback.Success);
            if (!ClosingOrDisposed) MessageBox.Show(this, detail, operation, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        if (complete && receipt is not null)
        {
            await ConnectAsync();
            if (selectedAfter is not null) SelectDatabase(selectedAfter);
        }
        else if (!complete) InvalidateConnection();
    }

    private async Task CreateDatabaseAsync()
    {
        var spec = _session; var server = _inventory?.Server;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal()) return;
        var name = AskLifecycleName("Create database", "NewDatabase"); if (name is null) return;
        var directory = PickSqlDirectory("New database data and log directory"); if (directory is null) return;
        var paths = SqlUtilityEngine.NewDatabasePaths(name, directory);
        await RunLifecycleAsync("Create database", name, async ct =>
        {
            if (!ReviewLifecycle("Create new database", "Instance: " + server.Name + "\r\nDatabase: " + name +
                "\r\n\r\n" + string.Join("\r\n", paths) + "\r\nExisting database/files will not be overwritten.")) return null;
            return await Task.Run(() => SqlUtilityEngine.CreateDatabaseAsync(spec, server, name, directory, ct), ct);
        });
    }

    private async Task AttachDatabaseAsync()
    {
        var spec = _session; var server = _inventory?.Server;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal()) return;
        var name = AskLifecycleName("Attach database", "AttachedDatabase"); if (name is null) return;
        using var picker = new OpenFileDialog { Title = "Select complete detached MDF/NDF/LDF file set",
            Filter = "SQL database files (*.mdf;*.ndf;*.ldf)|*.mdf;*.ndf;*.ldf", CheckFileExists = true, Multiselect = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var paths = picker.FileNames; var progress = BackupProgress();
        await RunLifecycleAsync("Attach database", name, async ct =>
        {
            var plan = await Task.Run(() => SqlUtilityEngine.PrepareAttachAsync(spec, server, name, paths, progress, ct), ct);
            if (!ReviewLifecycle("Review ATTACH file set", "Instance: " + server.Name + "\r\n" + plan.Description +
                "\r\n\r\nSelect every original data and log file from a trusted, cleanly detached database. " +
                "SQL Server may resolve embedded paths and can modify supplied files during attach. " +
                "The full SQL file set can only be verified after attach; preserve independent copies. No ATTACH_REBUILD_LOG is issued.", name)) return null;
            return await Task.Run(() => SqlUtilityEngine.AttachDatabaseAsync(spec, server, plan, progress, ct), ct);
        });
    }

    private async Task DetachOrDropAsync(bool drop)
    {
        var spec = _session; var server = _inventory?.Server; var selected = ActiveDatabase;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal() || selected is not { Id: > 4, State: "ONLINE" }) return;
        var safety = PickSafetyBackup(); if (safety is null) return;
        var progress = BackupProgress();
        await RunLifecycleAsync(drop ? "Drop database" : "Detach database", null, async ct =>
        {
            var plan = await Task.Run(() => SqlUtilityEngine.PreviewLifecycleAsync(spec, server, selected, ct), ct);
            if (!ReviewLifecycle(drop ? "Confirm permanent DROP" : "Confirm DETACH", "Instance: " + server.Name + "\r\n" +
                plan.Description + "\r\n\r\nSafety backup: " + safety + "\r\nStop application and disconnect clients first. No forced disconnection.\r\n" +
                (drop ? "SQL DROP permanently removes the database and its registered physical files. Recovery relies on the retained backup." :
                    "DETACH removes the catalog registration, not the physical files."), selected.Name)) return null;
            return await Task.Run(() => SqlUtilityEngine.DetachOrDropAsync(spec, server, plan, safety, drop, progress, ct), ct);
        });
    }

    private async Task RestoreExistingDatabaseAsync()
    {
        var spec = _session; var server = _inventory?.Server; var selected = ActiveDatabase;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal() || selected is not { Id: > 4, State: "ONLINE" }) return;
        var source = PickBackupFile(); if (source is null) return;
        var directory = Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase)
            ? PickSqlDirectory("Temporary ZIP extraction directory") : Path.GetDirectoryName(source);
        if (directory is null) return;
        var safety = PickSafetyBackup(); if (safety is null) return;
        var progress = BackupProgress();
        await RunLifecycleAsync("Restore existing database", selected.Name, async ct =>
        {
            using var plan = await Task.Run(() => SqlUtilityEngine.PrepareExistingRestoreAsync(spec, server, selected,
                source, directory, progress, ct), ct);
            try
            {
                if (!ReviewLifecycle("Confirm destructive existing database RESTORE", "Instance: " + server.Name +
                    "\r\n" + plan.Description + "\r\n\r\nSafety backup: " + safety +
                    "\r\nSQL WITH REPLACE discards current contents in favor of selected backup. " +
                    "Changes after the safety backup may be lost. This is not a tail-log or point-in-time workflow.", selected.Name)) return null;
                return await Task.Run(() => SqlUtilityEngine.RestoreExistingAsync(spec, server, plan, safety, progress, ct), ct);
            }
            finally
            {
                plan.Dispose();
                if (plan.Input.CleanupWarning is { } warning) ReportLifecycleNotice("[SQL UTILITY] " + warning);
            }
        });
    }

    private async Task MoveDatabaseAsync()
    {
        var spec = _session; var server = _inventory?.Server; var selected = ActiveDatabase;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal() || selected is not { Id: > 4, State: "ONLINE" }) return;
        var directory = PickSqlDirectory("Move destination directory"); if (directory is null) return;
        var safety = PickSafetyBackup(); if (safety is null) return;
        var progress = BackupProgress();
        await RunLifecycleAsync("Move database", selected.Name, async ct =>
        {
            var plan = await Task.Run(() => SqlUtilityEngine.PrepareMoveAsync(spec, server, selected, directory, ct), ct);
            if (!ReviewLifecycle("Review database relocation", "Instance: " + server.Name + "\r\n" + plan.Description +
                "\r\n\r\nSafety backup: " + safety + "\r\nStop application and disconnect clients first. " +
                "Detach, copy all files without overwrite, verify SHA-256, attach copies and verify catalog. Original files stay intact. " +
                "An interrupted move can leave the database detached; use retained files/backup after reviewing the actual catalog.", selected.Name)) return null;
            return await Task.Run(() => SqlUtilityEngine.MoveDatabaseAsync(spec, server, plan, safety, progress, ct), ct);
        });
    }
}
