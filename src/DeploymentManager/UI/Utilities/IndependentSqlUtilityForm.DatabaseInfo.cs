using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private async Task OpenDatabaseFileFolderAsync()
    {
        if (Busy || _session is not { } spec || _inventory?.Server is not { } server ||
            ActiveDatabase is not { } target || !IsVerifiedLocal()) return;

        await WorkAsync("Reading physical file locations", async ct =>
        {
            var files = await SqlUtilityEngine.DatabaseFilesAsync(spec, server, target.Name, ct);
            ct.ThrowIfCancellationRequested();
            if (ClosingOrDisposed || _session != spec || ActiveDatabase != target) return;

            var folders = files.Select(file => Path.GetDirectoryName(file.Path))
                .OfType<string>().Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (folders.Length == 0) throw new IOException("SQL Server did not return a physical folder for " + target.Name + ".");
            if (folders.Length == 1)
            {
                OpenLocalPhysicalFolder(folders[0]);
                return;
            }

            using var dialog = new GwdForm
            {
                Text = "Open Physical File Folder — " + target.Name,
                Size = new Size(720, 275), StartPosition = FormStartPosition.CenterParent
            };
            GwdUi.ConfigureForm(dialog);
            var choices = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Database file folders", HorizontalScrollbar = true };
            choices.Items.AddRange(folders);
            choices.SelectedIndex = 0;
            var actions = UtilityWindowUi.Toolbar();
            actions.Dock = DockStyle.Bottom;
            var open = UtilityWindowUi.Action("Open folder", "folder", primary: true);
            open.DialogResult = DialogResult.OK;
            var cancel = UtilityWindowUi.Action("Cancel", "stop");
            cancel.DialogResult = DialogResult.Cancel;
            actions.Controls.AddRange([open, cancel]);
            dialog.Controls.Add(choices);
            dialog.Controls.Add(actions);
            dialog.AcceptButton = open;
            dialog.CancelButton = cancel;
            choices.DoubleClick += (_, _) => dialog.DialogResult = DialogResult.OK;
            GwdUi.StyleTree(dialog);
            if (dialog.ShowDialog(this) == DialogResult.OK && choices.SelectedItem is string folder)
                OpenLocalPhysicalFolder(folder);
        });
    }

    private Task ShowDatabasePropertiesAsync()
    {
        if (!Busy && _inventory?.Server is { } server && _catalogSelection is { } database)
        {
            var properties = string.Join(Environment.NewLine, new[]
            {
                "Server: " + server.Name, "Database: " + database.Name, "Database ID: " + database.Id,
                "Created: " + database.Created.ToString("g"), "State: " + database.State,
                "Recovery model: " + database.Recovery, "Read only: " + (database.ReadOnly ? "Yes" : "No"),
                "Accessible: " + (database.Accessible ? "Yes" : "No"), $"Allocated size: {database.Megabytes:N1} MiB"
            });
            MessageBox.Show(this, properties, database.Name + " — Properties", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        return Task.CompletedTask;
    }
}
