using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private sealed record SqliteInstallSelection(string Source, string Key, string File, string Site, string Pool,
        string Host, string HostingRoot, string BuildMode)
    {
        internal static SqliteInstallSelection From(DeploymentProfile profile) => new(
            SqliteStartupInitialization.SourceFolder(profile), profile.ConnectionStringName, profile.DatabaseFilePath,
            profile.SiteName, profile.AppPoolName, profile.TargetHost, profile.HostingRoot, profile.BuildMode);
    }
    private SqliteInstallSelection? _confirmedSqliteInstall;

    private void RequireCurrentSqliteInstallConsent(DeploymentProfile owner)
    {
        if (owner.DatabaseProvider != "SQLite" || owner.DatabaseMode != DatabaseContract.Local ||
            owner.BuildMode == "Fast Local Test" || IsRemoteTarget || ClassicWorkflow) return;
        if (SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(owner), owner) is null) return;
        if (SourceMetadata.OptionalFile(DatabaseContract.RequireLocalFile(owner))) return;
        if (owner.DatabaseCreationPolicy != "Application initializes" || _confirmedSqliteInstall != SqliteInstallSelection.From(owner))
            throw new IOException("Confirm first installation for this IIS target and data folder on the Database page, or select the previous database.");
    }

    private void BuildDeclaredSqlitePage(DeploymentProfile owner, FlowLayoutPanel body, string relative, string? health)
    {
        var session = _projectSession;
        var sessionDeployment = _deployment;
        AddDatabaseTypeSelector(body);
        _pageDescription.Text = owner.BuildMode == "Full IIS Deploy"
            ? "Use a database from a previous installation or confirm a first installation on this server."
            : "Select the existing database for this deployment.";
        var root = new TextBox { Width = 560, Text = ProjectStorage.Data(owner), AccessibleName = "Persistent data folder" };
        var browse = new Button { AutoSize = true, Text = "Browse Folder...", AccessibleName = "Browse persistent data folder" };
        var apply = new Button { AutoSize = true, Text = "Use folder" };
        var file = new TextBox { Width = 660, ReadOnly = true, AccessibleName = "Persistent SQLite database" };
        var status = new Label { AutoSize = true, MaximumSize = new Size(740, 0) };
        var existing = new Button { AutoSize = true, Text = "Select existing or restored database..." };
        var confirm = new Button { AutoSize = true, Text = "Confirm first installation...", Enabled = false };
        var refresh = new Button { AutoSize = true, Text = "Recheck" };
        body.Controls.Add(new Label { AutoSize = true, Text = "Persistent data folder" });
        body.Controls.Add(Wrap(root, browse, apply));
        body.Controls.Add(new Label { AutoSize = true, Text = "SQLite database for " + owner.ConnectionStringName });
        body.Controls.Add(file);
        body.Controls.Add(status);
        body.Controls.Add(Wrap(existing, confirm, refresh));
        _content.Controls.Add(body);

        if (_confirmedSqliteInstall != SqliteInstallSelection.From(owner)) owner.DatabaseCreationPolicy = "";
        var generation = 0;
        var applyingRoot = false;
        bool Current(int request, SqliteInstallSelection target) => IsCurrentProjectSession(session) && request == generation && !body.IsDisposed &&
            !body.Disposing && ReferenceEquals(_profile, owner) && target == SqliteInstallSelection.From(owner);
        void Revoke()
        {
            _confirmedSqliteInstall = null;
            owner.DatabaseCreationPolicy = "";
            confirm.Enabled = false;
        }
        void ShowState(string text, Color color)
        {
            status.Text = text;
            status.ForeColor = color;
        }
        async Task Inspect()
        {
            var request = ++generation;
            var snapshot = owner.SnapshotForHealth();
            var target = SqliteInstallSelection.From(snapshot);
            confirm.Enabled = false;
            ShowState("Checking the database location and selected IIS target...", Color.DimGray);
            try
            {
                var path = snapshot.DatabaseFilePath;
                SqliteStartupInitialization.ValidatePlacement(snapshot, path, relative);
                if (SourceMetadata.OptionalFile(path))
                {
                    var valid = DatabaseContract.RequireExistingLocalFile(snapshot);
                    await Task.Run(() => SqliteSnapshotIntegrity.OpenExistingReadOnly(valid));
                    if (!Current(request, target)) return;
                    Revoke();
                    if (health is not null && owner.HealthPath == "/") owner.HealthPath = health;
                    ShowState("Existing database — reuse. SQLite metadata verified read-only. This also applies when moving to a new IIS server.", Color.ForestGreen);
                    return;
                }
                if (snapshot.BuildMode != "Full IIS Deploy")
                {
                    Revoke();
                    ShowState("This deployment mode requires an existing database. Select or restore it, or use Full IIS Deploy for a new installation.", Color.DarkOrange);
                    return;
                }
                if (RequiresExistingIisTarget || snapshot.UseDefaultIisWebsite ||
                    await sessionDeployment.GetSitePhysicalPathAsync(snapshot, session.Token) is not null)
                {
                    if (!Current(request, target)) return;
                    Revoke();
                    ShowState("Database missing for an existing IIS target. Locate the previous database or restore its backup before deploying.", Color.Firebrick);
                    return;
                }
                if (!Current(request, target)) return;
                // Exercise the same read-only path checks as the deployment before offering consent.
                snapshot.DatabaseCreationPolicy = "Application initializes";
                DatabaseContract.RequireLocalFile(snapshot);
                confirm.Enabled = true;
                if (_confirmedSqliteInstall == target && owner.DatabaseCreationPolicy == "Application initializes")
                    ShowState("First installation confirmed. The application will create its database on first startup.", Color.ForestGreen);
                else
                    ShowState("New IIS target and unused data location. If this application ran elsewhere, select its existing database. Otherwise confirm a first installation.", Color.DarkOrange);
            }
            catch (Exception ex)
            {
                if (!Current(request, target)) return;
                Revoke();
                ShowState(SecretRedactor.Redact(ex.Message), Color.Firebrick);
            }
        }

        async Task SelectRoot(string selectedRoot, string? selectedFile = null)
        {
            try
            {
                var candidate = owner.SnapshotForHealth();
                candidate.PersistentDataRoot = selectedRoot.Trim();
                candidate.DatabaseFilePath = SqliteStartupInitialization.ExpectedFile(candidate, relative);
                ProjectStorage.Validate(candidate);
                if (selectedFile is not null)
                {
                    DatabaseContract.RequireExistingLocalFile(candidate);
                    if (MessageBox.Show(this, $"Use this database and its persistent data folder?\r\n\r\n{candidate.DatabaseFilePath}\r\nFolder: {candidate.PersistentDataRoot}",
                            "Use existing database", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                }
                Revoke();
                owner.PersistentDataRoot = candidate.PersistentDataRoot;
                owner.DatabaseFilePath = candidate.DatabaseFilePath;
                if (selectedFile is not null && health is not null && owner.HealthPath == "/") owner.HealthPath = health;
                owner.DatabaseSelectionSource = SqliteStartupInitialization.SourceFolder(owner);
                applyingRoot = true;
                try { root.Text = ProjectStorage.Data(owner); }
                finally { applyingRoot = false; }
                file.Text = owner.DatabaseFilePath;
                InvalidateEnvironmentEvidence();
                await Inspect();
                if (!body.IsDisposed) UpdateNavigationState();
            }
            catch (Exception ex) { if (!body.IsDisposed) ShowState(SecretRedactor.Redact(ex.Message), Color.Firebrick); }
        }
        root.TextChanged += (_, _) =>
        {
            if (applyingRoot) return;
            ++generation;
            Revoke();
            owner.DatabaseFilePath = "";
            file.Clear();
            ShowState("Choose Use folder to review the database path.", Color.DarkOrange);
            UpdateNavigationState();
        };
        browse.Click += async (_, _) =>
        {
            using var pick = new FolderBrowserDialog
            {
                Description = "Choose the dedicated persistent data folder for SQLite",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };
            var currentFolder = root.Text.Trim();
            if (Directory.Exists(currentFolder)) pick.SelectedPath = currentFolder;
            // Reuse the manual path validation and revoke first-install consent only on selection.
            if (pick.ShowDialog(this) == DialogResult.OK)
                await SelectRoot(pick.SelectedPath);
        };
        apply.Click += async (_, _) => await SelectRoot(root.Text);
        existing.Click += async (_, _) =>
        {
            using var pick = new OpenFileDialog { Title = "Select the existing or restored SQLite database",
                Filter = "SQLite databases (*.db;*.sqlite;*.sqlite3;*.db3)|*.db;*.sqlite;*.sqlite3;*.db3|All files|*.*", CheckFileExists = true };
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            try { await SelectRoot(SqliteStartupInitialization.RootForExistingFile(pick.FileName, relative), pick.FileName); }
            catch (Exception ex) { ShowState(SecretRedactor.Redact(ex.Message), Color.Firebrick); }
        };
        refresh.Click += async (_, _) => await Inspect();
        confirm.Click += async (_, _) =>
        {
            var message = $"Create a new database for IIS site '{owner.SiteName}' on first startup?\r\n\r\n{owner.DatabaseFilePath}\r\n\r\nIf this application has previous data on another server, cancel and select its restored database.";
            if (health is not null) message += "\r\n\r\nApplication health check: " + health;
            if (MessageBox.Show(this, message, "First installation", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            _confirmedSqliteInstall = SqliteInstallSelection.From(owner);
            owner.DatabaseCreationPolicy = "Application initializes";
            if (health is not null) owner.HealthPath = health;
            await Inspect();
            if (!body.IsDisposed) UpdateNavigationState();
        };
        try
        {
            var expected = SqliteStartupInitialization.ExpectedFile(owner, relative);
            if (string.IsNullOrWhiteSpace(owner.DatabaseFilePath)) owner.DatabaseFilePath = expected;
            file.Text = owner.DatabaseFilePath;
            _ = Inspect();
        }
        catch (Exception ex)
        {
            Revoke();
            ShowState("Choose a valid persistent data folder. " + SecretRedactor.Redact(ex.Message), Color.Firebrick);
        }
    }
}
