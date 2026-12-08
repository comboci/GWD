using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private async Task ShowTransactionLogAsync()
    {
        if (Busy || _session is not { } spec || _inventory?.Server is not { } server ||
            ActiveDatabase is not { Id: > 4, Accessible: true, State: "ONLINE" } selected) return;
        await WorkAsync("Reading transaction log usage", async ct =>
        {
            var space = await SqlUtilityEngine.InspectLogAsync(spec, server, selected, ct);
            if (!ClosingOrDisposed) MessageBox.Show(this, server.Name + "\r\n" + space.Description,
                "Transaction log", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
    }

    private Task ClearTransactionLogAsync() => MaintainTransactionLogAsync(SqlUtilityEngine.LogOperation.Clear);
    private Task ShrinkTransactionLogAsync() => MaintainTransactionLogAsync(SqlUtilityEngine.LogOperation.Shrink);
    private Task BackupTransactionLogAsync() => MaintainTransactionLogAsync(SqlUtilityEngine.LogOperation.Backup);

    private (SqlUtilityEngine.LogFile File, int Size)? PickLogShrinkTarget(SqlUtilityEngine.LogSpace space)
    {
        var eligible = space.Files.Where(f => f.Bytes > 1048576L).ToArray();
        if (eligible.Length == 0) throw new IOException("All transaction log files are already 1 MiB or smaller.");
        using var dialog = new GwdForm { Text = "Shrink log file — " + space.Database.Name, Width = 620, Height = 250,
            StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var file = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Transaction log file" };
        var size = new NumericUpDown { Dock = DockStyle.Top, Minimum = 1, AccessibleName = "Target size in MiB" };
        file.Items.AddRange(eligible);
        file.SelectedIndexChanged += (_, _) =>
        {
            if (file.SelectedItem is not SqlUtilityEngine.LogFile selected) return;
            size.Maximum = Math.Min(int.MaxValue, (selected.Bytes - 1) / 1048576L);
            size.Value = Math.Min(64m, size.Maximum);
        };
        file.SelectedIndex = 0;
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var next = UtilityWindowUi.Action("Review shrink", "run"); next.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([next, cancel]);
        dialog.Controls.Add(size);
        dialog.Controls.Add(new Label { Text = "Target size (MiB)", Dock = DockStyle.Top, AutoSize = true });
        dialog.Controls.Add(file);
        dialog.Controls.Add(new Label { Text = "Transaction log file", Dock = DockStyle.Top, AutoSize = true });
        dialog.Controls.Add(bar); dialog.CancelButton = cancel; dialog.AcceptButton = next;
        GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK && file.SelectedItem is SqlUtilityEngine.LogFile chosen
            ? (chosen, (int)size.Value) : null;
    }

    private string? PickTransactionLogBackup()
    {
        using var picker = new SaveFileDialog { Title = "New transaction log backup (retain for point-in-time recovery)",
            Filter = "SQL transaction log backup (*.trn)|*.trn", AddExtension = true, DefaultExt = "trn",
            OverwritePrompt = true, FileName = "TransactionLog-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private async Task MaintainTransactionLogAsync(SqlUtilityEngine.LogOperation operation)
    {
        if (!MayMutate || !IsVerifiedLocal() || _session is not { } spec || _inventory?.Server is not { } server ||
            ActiveDatabase is not { Id: > 4, Accessible: true, State: "ONLINE", ReadOnly: false } selected) return;
        var title = operation switch
        {
            SqlUtilityEngine.LogOperation.Clear => "Clear Log",
            SqlUtilityEngine.LogOperation.Shrink => "Shrink Log",
            _ => "Log Backup"
        };
        var progress = BackupProgress();
        await RunLifecycleAsync(title, selected.Name, async ct =>
        {
            var space = await SqlUtilityEngine.InspectLogAsync(spec, server, selected, ct);
            string? output = null;
            SqlUtilityEngine.LogFile? file = null;
            var target = 0;
            string effect;
            if (SqlUtilityEngine.RequiresLogBackup(operation, space.RecoveryModel))
            {
                output = PickTransactionLogBackup(); if (output is null) return null;
                effect = $"Write and verify a regular transaction log backup at {output}. Keep this file with the restore chain. " +
                    "SQL Server can reuse eligible inactive log space after backup. The physical files retain their size.";
            }
            else if (operation == SqlUtilityEngine.LogOperation.Shrink)
            {
                var choice = PickLogShrinkTarget(space); if (choice is null) return null;
                (file, target) = choice.Value;
                effect = $"Shrink {file.Name} toward {target:N0} MiB. SQL Server can release only inactive log segments at the end of this file.";
            }
            else effect = "Run CHECKPOINT in this SIMPLE recovery database so SQL Server can reuse eligible inactive log space. " +
                "Active transactions may delay reuse. The physical files retain their size.";
            if (!ReviewLifecycle(title, server.Name + "\r\n" + space.Description + "\r\n\r\n" + effect)) return null;
            return await SqlUtilityEngine.MaintainLogAsync(spec, server, space, operation, file, target, output, progress, ct);
        });
    }
}
