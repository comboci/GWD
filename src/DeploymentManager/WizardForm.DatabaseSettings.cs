using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool EditDatabaseConfiguration(DeploymentProfile owner,IWin32Window parent)
    {
        using var form=new GwdForm{Text="Database / Connection Settings",StartPosition=FormStartPosition.CenterParent,Width=760,Height=590};
        var grid=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,AutoScroll=true,Padding=new Padding(16)};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        void Row(string caption,Control c){var i=grid.RowCount++;grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));grid.Controls.Add(new Label{Text=caption,AutoSize=true},0,i);grid.Controls.Add(c,1,i);}
        var mode=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};mode.Items.AddRange([DatabaseContract.Unknown,DatabaseContract.SqlServer,DatabaseContract.Local,DatabaseContract.External,DatabaseContract.None]);mode.SelectedItem=owner.DatabaseMode;Row("Database type",mode);
        var provider=new ComboBox{DropDownStyle=ComboBoxStyle.DropDown,Dock=DockStyle.Fill};provider.Items.AddRange(["SQLite","Access","System.Data.Odbc","Npgsql","MySqlConnector","MySql.Data.MySqlClient"]);provider.Text=owner.DatabaseProvider;Row("Provider / invariant name",provider);
        var key=new ComboBox{Text=owner.ConnectionStringName,Dock=DockStyle.Fill,DropDownStyle=ComboBoxStyle.DropDown};Row("Connection string name",key);
        try { key.Items.AddRange(DatabaseContract.Connections(owner).Keys.Cast<object>().ToArray()); }
        catch(Exception ex) when(ex is IOException or ArgumentException or System.Text.Json.JsonException or System.Xml.XmlException or UnauthorizedAccessException or InvalidDataException)
        { key.AccessibleDescription="Source keys unavailable; enter the declared key."; }
        var external=new TextBox{Dock=DockStyle.Fill,Text=owner.ExternalConnectionTarget,PlaceholderText="Leave blank to use the application connection"};
        Row("External target (no secrets)",external);
        var target=new TextBox{Dock=DockStyle.Fill, UseSystemPasswordChar=true, PlaceholderText="Optional SQL Server or file connection"};
        Row("Import connection target",target);
        var defaults = SqlUtilityProjectDefaults.TryCreate(owner);
        var db=new TextBox{Text=owner.DatabaseName,Dock=DockStyle.Fill};Row("SQL database name",db);
        var instance=new TextBox{Text=owner.SqlInstance,Dock=DockStyle.Fill};Row("SQL instance",instance);
        var auth = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        auth.Items.AddRange(["Windows Authentication", "SQL Authentication"]);
        auth.SelectedIndex = (defaults?.Integrated ?? owner.UseWindowsAuthentication) ? 0 : 1;
        Row("Authentication", auth);
        var login = new TextBox { Text = defaults?.User ?? owner.SqlUserName, Dock = DockStyle.Fill };
        Row("SQL login", login);
        var password = new TextBox { UseSystemPasswordChar = true, Dock = DockStyle.Fill,
            Text = defaults?.Password ?? (owner.SqlCredentialConfigured ? owner.SqlPassword : "") };
        Row("Session password", password);
        var explicitPassword = owner.SqlCredentialConfigured;
        void UpdatePasswordHint() => password.PlaceholderText = explicitPassword
            ? "Session password is empty" : "Use the credential from the matching source connection";
        UpdatePasswordHint();
        password.TextChanged += (_, _) => { explicitPassword = true; UpdatePasswordHint(); };
        void ResetCredential()
        {
            password.Clear();
            explicitPassword = false;
            UpdatePasswordHint();
        }
        instance.TextChanged += (_, _) => ResetCredential();
        db.TextChanged += (_, _) => ResetCredential();
        key.TextChanged += (_, _) => ResetCredential();
        login.TextChanged += (_, _) => ResetCredential();
        var file=new TextBox{Text=owner.DatabaseFilePath,Dock=DockStyle.Fill};Row("SQLite / MDB / ACCDB file",file);
        var browse=new Button{Text="Choose database file...",AutoSize=true};Row("",browse);
        browse.Click+=(_,_)=>{using var pick=new OpenFileDialog{Title="Choose existing database, or intended SQLite filename",Filter="Database files (*.db;*.sqlite;*.sqlite3;*.db3;*.mdb;*.accdb)|*.db;*.sqlite;*.sqlite3;*.db3;*.mdb;*.accdb",CheckFileExists=false};if(pick.ShowDialog(form)==DialogResult.OK)file.Text=pick.FileName;};
        var create=new CheckBox{Text="The application initializes its SQLite schema if this file is missing",AutoSize=true,Checked=owner.DatabaseCreationPolicy=="Application initializes"};Row("First SQLite installation",create);
        var detail=new Label{AutoSize=true,MaximumSize=new Size(500,0),Text="For local databases select a dedicated path outside the source, IIS publish, repository and backup trees. Access requires an existing valid database and installed matching provider. SQL Server storage is confirmed after the actual connection is verified. No credentials are stored in the profile."};Row("Policy",detail);
        var buttons=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Bottom,FlowDirection=FlowDirection.RightToLeft};
        var save=new Button{Text="Apply to project",DialogResult=DialogResult.OK,AutoSize=true};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,AutoSize=true};
        buttons.Controls.AddRange([cancel,save]);form.Controls.Add(grid);form.Controls.Add(buttons);form.CancelButton=cancel;
        void Enable()
        {
            var local = mode.Text == DatabaseContract.Local;
            var sql = mode.Text == DatabaseContract.SqlServer;
            provider.Enabled = local || mode.Text == DatabaseContract.External;
            file.Enabled = browse.Enabled = local;
            target.Enabled = sql || local;
            external.Enabled = mode.Text == DatabaseContract.External;
            create.Enabled = local && provider.Text == "SQLite";
            key.Enabled = mode.Text != DatabaseContract.None;
            db.Enabled = instance.Enabled = auth.Enabled = sql;
            login.Enabled = password.Enabled = sql && auth.SelectedIndex == 1;
        }
        var lastKey = key.Text;
        void UseSelectedKey()
        {
            if (string.Equals(lastKey, key.Text, StringComparison.OrdinalIgnoreCase)) return;
            lastKey = key.Text;
            if (string.IsNullOrWhiteSpace(lastKey)) return;
            var prepared=owner.BuildMode=="Prepared IIS Publish";
            var found=DatabaseContract.Detect(prepared?owner.ReadyPublishFolder:owner.SourceFolder,prepared?null:owner.ApiProjectPath,key.Text);
            detail.Text=found.Detail;
            if(found.Mode==DatabaseContract.Unknown)return;
            mode.SelectedItem=found.Mode;provider.Text=found.Provider;
            instance.Text=found.SqlInstance;db.Text=found.Name;
            auth.SelectedIndex = found.IntegratedSecurity == false ? 1 : 0;
            login.Text = found.SqlUser;
            if (found.Mode == DatabaseContract.SqlServer)
            {
                var candidate = owner.SnapshotForHealth();
                DatabaseContract.AdoptDetection(candidate, found, prepared ? owner.ReadyPublishFolder : owner.SourceFolder, preserve: false);
                password.Text = SqlUtilityProjectDefaults.TryCreate(candidate)?.Password ?? "";
                explicitPassword = false;
                UpdatePasswordHint();
            }
            file.Text=!string.IsNullOrEmpty(found.SuggestedFile)&&Path.IsPathFullyQualified(found.SuggestedFile)?found.SuggestedFile:"";
            create.Checked=false;target.Clear();Enable();
        }
        key.SelectionChangeCommitted += (_, _) => UseSelectedKey();
        key.Validated += (_, _) => UseSelectedKey();
        auth.SelectedIndexChanged += (_, _) => { ResetCredential(); Enable(); };
        mode.SelectedIndexChanged+=(_,_)=>{ ResetCredential(); Enable(); };provider.TextChanged+=(_,_)=>Enable();Enable();
        var staged=owner.SnapshotForHealth();
        form.FormClosing += (_, e) =>
        {
            if(form.DialogResult!=DialogResult.OK)return;
            try
            {
                staged.ExternalConnectionTarget=mode.Text==DatabaseContract.External?external.Text.Trim():"";
                staged.DatabaseMode=mode.Text;staged.DatabaseProvider=mode.Text is DatabaseContract.Local or DatabaseContract.External?provider.Text.Trim():mode.Text==DatabaseContract.SqlServer?"SqlServer":"";
                staged.ConnectionStringName=mode.Text is DatabaseContract.Local or DatabaseContract.SqlServer or DatabaseContract.External?key.Text.Trim():"";
                staged.DatabaseName=mode.Text==DatabaseContract.SqlServer?db.Text.Trim():"";staged.SqlInstance=mode.Text==DatabaseContract.SqlServer?instance.Text.Trim():"";
                staged.DatabaseFilePath=mode.Text==DatabaseContract.Local?file.Text.Trim():"";
                staged.DatabaseSelectionSource=owner.BuildMode=="Prepared IIS Publish"?owner.ReadyPublishFolder:owner.SourceFolder;
                if(mode.Text==DatabaseContract.Local){staged.DatabaseCreationPolicy=create.Checked&&provider.Text=="SQLite"?"Application initializes":"";staged.DatabaseCreationDirectory="";}
                else if(mode.Text!=owner.DatabaseMode||staged.DatabaseName!=owner.DatabaseName||staged.SqlInstance!=owner.SqlInstance)
                {staged.DatabaseCreationPolicy="";staged.DatabaseCreationDirectory="";staged.DatabaseCreationInstance="";staged.DatabaseCreationName="";}
                staged.UseWindowsAuthentication = mode.Text != DatabaseContract.SqlServer || auth.SelectedIndex == 0;
                staged.SqlUserName = staged.UseWindowsAuthentication ? "" : login.Text.Trim();
                staged.SqlPassword = !staged.UseWindowsAuthentication && explicitPassword ? password.Text : "";
                staged.SqlCredentialConfigured = !staged.UseWindowsAuthentication && explicitPassword;
                if(target.Enabled && target.TextLength>0) DatabaseContract.ImportTarget(staged,target.Text);
                DatabaseContract.RequireSelection(staged);
                if(staged.DatabaseMode==DatabaseContract.Local) DatabaseContract.ValidateLocalFileSelection(staged);
            }
            catch(Exception ex)
            {
                e.Cancel=true;
                MessageBox.Show(form,ex is ArgumentException ? "Invalid connection string." : SecretRedactor.Redact(ex.Message),
                    "Database settings incomplete",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
        };
        if(form.ShowDialog(parent)!=DialogResult.OK)return false;
        DatabaseContract.CopySelection(staged,owner);return true;
    }

    private string DatabaseTypeChoice() => _profile.DatabaseMode switch
    {
        DatabaseContract.SqlServer => "SQL Server",
        DatabaseContract.Local when _profile.DatabaseProvider == "SQLite" => "SQLite",
        DatabaseContract.Local when _profile.DatabaseProvider == "Access" => "Access",
        DatabaseContract.External => DatabaseContract.External,
        DatabaseContract.None => "No Database",
        _ => "Unknown"
    };

    // A provider override changes only the deployment profile. Never convert or
    // overwrite a source connection, a database file, or database credentials.
    private void ApplyDatabaseTypeOverride(string choice)
    {
        if (choice == DatabaseTypeChoice()) return;
        if (choice is not ("SQL Server" or "SQLite" or "Access" or "No Database" or DatabaseContract.External or "Unknown"))
            throw new ArgumentException("Unsupported database choice.", nameof(choice));
        CancelBackgroundVerification();
        _profile.ExternalConnectionTarget="";
        _profile.DatabaseMode = choice switch
        {
            "SQL Server" => DatabaseContract.SqlServer,
            "SQLite" or "Access" => DatabaseContract.Local,
            DatabaseContract.External => DatabaseContract.External,
            "No Database" => DatabaseContract.None,
            _ => DatabaseContract.Unknown
        };
        _profile.DatabaseProvider = choice == DatabaseContract.External ? "System.Data.Odbc" : choice == "SQL Server" ? "SqlServer" : choice is "SQLite" or "Access" ? choice : "";
        if (_profile.DatabaseMode is DatabaseContract.None or DatabaseContract.Unknown) _profile.ConnectionStringName = "";
        _profile.DatabaseName = _profile.SqlInstance = _profile.DatabaseFilePath = "";
        _profile.DatabaseCreationPolicy = _profile.DatabaseCreationDirectory = _profile.DatabaseCreationName = _profile.DatabaseCreationInstance = "";
        _profile.SqlPassword = ""; _profile.SqlCredentialConfigured = false;
        _profile.SqlUserName = ""; _profile.UseWindowsAuthentication = true;
        _profile.DatabaseSelectionSource = NavigationSourceKey().Folder;
        _autoSelectedSqlInstance = false;
        _sql.Connections.Invalidate(_profile, "Database provider changed");
        InvalidateEnvironmentEvidence();
    }

    private void AddDatabaseTypeSelector(FlowLayoutPanel body)
    {
        var mode = new ComboBox { Name = "DatabaseTypeOverride", DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        mode.Items.AddRange(["Unknown", "SQL Server", "SQLite", "Access", DatabaseContract.External, "No Database"]);
        mode.SelectedItem = DatabaseTypeChoice();
        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        row.Controls.Add(new Label { Text = "Database technology (detected or saved; change only if necessary)", AutoSize = true });
        row.Controls.Add(mode);
        var configure = new Button { AutoSize=true,Text="Connection string and key..." };
        row.Controls.Add(configure);
        configure.Click+=(_,_)=>{
            if(!CanNavigateInteractively() || !EditDatabaseConfiguration(_profile,this)) return;
            _sql.Connections.Invalidate(_profile,"Database settings changed");
            InvalidateEnvironmentEvidence();
            RebuildCurrentPage();
        };
        row.Controls.Add(new Label { Text = "Changing provider does not migrate data or convert application code. A compatible source connection is required.", AutoSize = true, MaximumSize = new Size(740, 0) });
        body.Controls.Add(row);
        body.Controls.SetChildIndex(row, 0);
        mode.SelectionChangeCommitted += (_, _) =>
        {
            if (!CanNavigateInteractively() || mode.SelectedItem is not string choice || choice == DatabaseTypeChoice()) return;
            if (choice == "No Database" && MessageBox.Show(this,
                "Confirm that the selected application needs no database. This only changes the deployment profile; it does not migrate or remove a database.",
                "Confirm no database", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                mode.SelectedItem = DatabaseTypeChoice();
                return;
            }
            ApplyDatabaseTypeOverride(choice);
            RebuildCurrentPage();
        };
    }

    private void BuildUnresolvedDatabasePage()
    {
        _pageTitle.Text = "Database / Connection Settings";
        _pageDescription.Text = _profile.DatabaseMode == DatabaseContract.None
            ? "No database selected. Next skips this stage for subsequent navigation."
            : "No authoritative provider was found. Review the source configuration or explicitly correct the provider here.";
        var body = VerticalPanel();
        AddDatabaseTypeSelector(body);
        if (_profile.DatabaseMode==DatabaseContract.External)
        {
            _pageDescription.Text="Verify a named existing connection using the installed x64 provider.";
            var check=new Button{Text="Check provider and connection",AutoSize=true};
            var status=new Label{AutoSize=true,Text=_profile.DatabaseProvider+" / "+_profile.ConnectionStringName};
            body.Controls.Add(check);body.Controls.Add(status);
            check.Click+=async(_,_)=>await BusyAsync(check,async()=>{
                var detail=await DatabaseProviderProbe.VerifyAsync(_profile.SnapshotForHealth());
                if(!status.IsDisposed)status.Text=detail;
            });
        }
        _content.Controls.Add(body);
    }

    // File-based providers use the ordinary database stage, not a project-specific
    // workflow. The profile is the single source of settings; no database is created here.
    private void BuildLocalDatabasePage()
    {
        _pageTitle.Text = "Database — " + _profile.DatabaseProvider;
        _pageDescription.Text = "Verify the configured connection and persistent database location. Existing files are never replaced by this stage.";
        var owner = _profile;
        var body = VerticalPanel();
        if (!ClassicWorkflow && !IsRemoteTarget && owner.DatabaseProvider == "SQLite")
        {
            try
            {
                var source = SqliteStartupInitialization.SourceFolder(owner);
                if (SqliteStartupInitialization.ReadRelativeFile(source, owner) is string relative)
                {
                    BuildDeclaredSqlitePage(owner, body, relative, SqliteStartupInitialization.ReadHealthPath(source, owner));
                    return;
                }
            }
            catch (Exception ex)
            {
                AddDatabaseTypeSelector(body);
                body.Controls.Add(new Label { AutoSize = true, Text = SecretRedactor.Redact(ex.Message), ForeColor = Color.Firebrick });
                _content.Controls.Add(body);
                return;
            }
        }
        var provider = new Label { Text = "Detected provider: " + owner.DatabaseProvider, AutoSize = true };
        var key = new TextBox { Text = owner.ConnectionStringName, Width = 420 };
        var file = new TextBox { Text = owner.DatabaseFilePath, Width = 620 };
        var browse = new Button { Text = "Choose database file...", AutoSize = true };
        var creation = new CheckBox
        {
            Text = "The application initializes its SQLite schema if this file is missing",
            AutoSize = true, Enabled = !ClassicWorkflow && owner.DatabaseProvider == "SQLite",
            Checked = !ClassicWorkflow && owner.DatabaseProvider == "SQLite" && owner.DatabaseCreationPolicy == "Application initializes"
        };
        var status = new Label { Text = "Placement not checked for this visit.", AutoSize = true, MaximumSize = new Size(740, 0) };
        var check = new Button { Text = "Check database placement", AutoSize = true };
        AddDatabaseTypeSelector(body);
        body.Controls.Add(provider);
        body.Controls.Add(new Label { Text = "Connection string name", AutoSize = true });
        body.Controls.Add(key);
        body.Controls.Add(new Label { Text = "Persistent database file (absolute path)", AutoSize = true });
        body.Controls.Add(file);
        body.Controls.Add(browse);
        body.Controls.Add(creation);
        body.Controls.Add(new Label
        {
            Text = "Keep this file outside the source, build workspace, hosting, repository and backup trees. The parent directory must already exist. Access requires an existing database. SQLite creation requires explicit application-owned initialization. This check does not verify the application schema or runtime permissions.",
            AutoSize = true, MaximumSize = new Size(740, 0)
        });
        body.Controls.Add(check);
        body.Controls.Add(status);
        void Changed()
        {
            owner.ConnectionStringName = key.Text.Trim();
            owner.DatabaseFilePath = file.Text.Trim();
            owner.DatabaseCreationPolicy = creation.Enabled && creation.Checked ? "Application initializes" : "";
            owner.DatabaseSelectionSource = owner.BuildMode == "Prepared IIS Publish" ? owner.ReadyPublishFolder : owner.SourceFolder;
            status.Text = "Settings changed — placement not checked.";
            status.ForeColor = Color.DimGray;
            UpdateNavigationState();
        }
        key.TextChanged += (_, _) => { creation.Checked = false; Changed(); };
        file.TextChanged += (_, _) => { creation.Checked = false; Changed(); };
        creation.CheckedChanged += (_, _) => Changed();
        browse.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog
            {
                Title = "Choose existing database or intended SQLite filename",
                Filter = owner.DatabaseProvider == "SQLite" ? "SQLite files (*.db;*.sqlite;*.sqlite3;*.db3)|*.db;*.sqlite;*.sqlite3;*.db3" : "Access files (*.mdb;*.accdb)|*.mdb;*.accdb",
                CheckFileExists = ClassicWorkflow || owner.DatabaseProvider != "SQLite"
            };
            if (picker.ShowDialog(this) == DialogResult.OK) file.Text = picker.FileName;
        };
        check.Click += async (_, _) =>
        {
            try
            {
                var path = ClassicWorkflow ? DatabaseContract.RequireExistingLocalFile(owner) : DatabaseContract.RequireLocalFile(owner);
                var startup = SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(owner),owner);
                if(startup is not null) SqliteStartupInitialization.ValidatePlacement(owner,path,startup);
                if(owner.DatabaseProvider=="Access")
                {
                    var snapshot=owner.SnapshotForHealth();
                    var result=await DatabaseProviderProbe.VerifyAsync(snapshot);
                    if(status.IsDisposed || owner.DatabaseFilePath!=snapshot.DatabaseFilePath || owner.ConnectionStringName!=snapshot.ConnectionStringName)return;
                    status.Text=result;status.ForeColor=Color.ForestGreen;return;
                }
                bool existing=File.Exists(path);
                if(existing)await Task.Run(()=>SqliteSnapshotIntegrity.OpenExistingReadOnly(path));
                if(status.IsDisposed || owner.DatabaseFilePath!=path)return;
                status.Text = existing
                    ? "Existing SQLite database opened read-only; schema metadata was readable."
                    : startup is null ? "New SQLite file location checked. No database has been created."
                    : "Declared one-time SQLite initialization: new dedicated IIS target required. No database has been created.";
                status.ForeColor = Color.ForestGreen;
            }
            catch (Exception ex)
            {
                status.Text = SecretRedactor.Redact(ex.Message);
                status.ForeColor = Color.Firebrick;
            }
        };
        _content.Controls.Add(body);
    }

    // First database installation is part of the ordinary Database stage.
    // Inspect the exact database after authentication. Existing databases keep
    // their files; a new database uses SQL Server defaults unless the operator
    // explicitly selects a custom directory.
    private (Action Invalidate, Func<Task> Inspect) AddSqlPlacementControls(FlowLayoutPanel body, GroupBox databaseBox, Label databaseState)
    {
        var owner = _profile;
        var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Width = 800 };
        var status = new Label { AutoSize = true, MaximumSize = new Size(740, 0), Text = "Database storage is checked automatically after SQL authentication." };
        var check = new Button { Text = "Recheck database storage", AutoSize = true };
        var policy = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, Enabled = false };
        policy.Items.AddRange(["SQL Server default", "Custom directory"]);
        policy.SelectedIndex = 0;
        var folder = new TextBox { Width = 620, Enabled = false };
        var browse = new Button { Text = "Browse directory...", AutoSize = true, Enabled = false };
        panel.Controls.Add(new Label { Text = "Database storage", AutoSize = true, Font = GwdUi.Section });
        panel.Controls.Add(status);
        panel.Controls.Add(check);
        panel.Controls.Add(policy);
        panel.Controls.Add(Wrap(folder, browse));
        body.Controls.Add(panel);
        body.Controls.SetChildIndex(panel, body.Controls.GetChildIndex(databaseBox) + 1);

        string? inspectedFingerprint = null;
        bool loading = false;
        int generation = 0;
        bool PageCurrent() => ReferenceEquals(owner, _profile) && !panel.IsDisposed && !panel.Disposing && _pageIndex == 5;
        bool Current() => PageCurrent() && inspectedFingerprint is not null &&
            inspectedFingerprint == _sql.Connections.Fingerprint(owner);
        void Refresh()
        {
            policy.Enabled = Current();
            folder.Enabled = browse.Enabled = policy.Enabled && policy.Text == "Custom directory";
        }
        void SetResult(string summary, string detail, Color color)
        {
            if (!PageCurrent()) return;
            databaseState.Text = summary;
            databaseState.ForeColor = color;
            status.Text = detail;
            status.ForeColor = color;
        }
        void Invalidate()
        {
            generation++;
            inspectedFingerprint = null;
            if (!PageCurrent()) return;
            Refresh();
            SetResult("Database not checked", "SQL selection changed. Verify the current connection to check database storage.", Color.DimGray);
        }
        void Edit()
        {
            if (loading || !Current()) return;
            // Selecting Custom is the explicit opt-in. An unfinished custom
            // path stays selected and is validated on Next/Deploy, not silently ignored.
            owner.DatabaseCreationPolicy = policy.Text;
            owner.DatabaseCreationDirectory = policy.Text == "Custom directory" ? folder.Text.Trim() : "";
            owner.DatabaseCreationName = owner.DatabaseName;
            owner.DatabaseCreationInstance = owner.SqlInstance;
            Refresh();
            if (policy.Text == "Custom directory")
            {
                try
                {
                    SqlServerService.RequireCreationSelection(owner);
                    SetResult("New database — custom directory", "Custom directory selected. Database will be created at Deploy.", Color.ForestGreen);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
                {
                    SetResult("Choose a valid custom directory", SecretRedactor.Redact(ex.Message), Color.DarkOrange);
                }
            }
            else SetResult("New database — SQL Server default", "No manual storage confirmation needed. Database will be created at Deploy.", Color.ForestGreen);
            UpdateNavigationState();
        }
        policy.SelectedIndexChanged += (_, _) => Edit();
        folder.TextChanged += (_, _) => Edit();
        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { ShowNewFolderButton = false };
            if (picker.ShowDialog(this) == DialogResult.OK) folder.Text = picker.SelectedPath;
        };

        async Task Inspect()
        {
            if (!PageCurrent()) return;
            var request = ++generation;
            inspectedFingerprint = null;
            Refresh();
            if (string.IsNullOrWhiteSpace(owner.SqlInstance) || string.IsNullOrWhiteSpace(owner.DatabaseName))
            {
                SetResult("Database selection required", "Select the SQL instance and enter the application database name.", Color.DarkOrange);
                return;
            }
            var snapshot = owner.SnapshotForHealth();
            var fingerprint = _sql.Connections.Fingerprint(owner);
            bool SameRequest() => PageCurrent() && request == generation && fingerprint == _sql.Connections.Fingerprint(owner);
            SetResult("Checking database...", "Reading database existence and storage metadata...", Color.DimGray);
            try
            {
                var placement = await _sql.InspectDatabasePlacementAsync(snapshot);
                if (!SameRequest()) return;
                if (placement.Exists)
                {
                    SetResult("Existing database — reuse", "Existing database files retained: " + string.Join("; ", placement.Files), Color.ForestGreen);
                    return;
                }
                if (ClassicWorkflow)
                {
                    SetResult("Existing database required", "Classic deployment requires an existing database; automatic creation is not supported for this workflow.", Color.DarkOrange);
                    return;
                }
                inspectedFingerprint = fingerprint;
                loading = true;
                try
                {
                    var custom = SqlServerService.HasCreationSelection(owner) && owner.DatabaseCreationPolicy == "Custom directory";
                    policy.SelectedItem = custom ? "Custom directory" : "SQL Server default";
                    folder.Text = custom ? owner.DatabaseCreationDirectory : "";
                }
                finally { loading = false; }
                // The engine uses these defaults even if the UI is never opened.
                SqlServerService.RequireCreationSelection(owner);
                SetResult(policy.Text == "Custom directory" ? "New database — custom directory" : "New database — SQL Server default",
                    policy.Text == "Custom directory"
                        ? "Saved custom directory validated. Database will be created at Deploy."
                        : "Database will be created at Deploy. SQL Server default data/log paths: " + placement.DefaultDataPath + " / " + placement.DefaultLogPath,
                    Color.ForestGreen);
            }
            catch (Exception ex)
            {
                if (SameRequest()) SetResult("Database storage not verified", SecretRedactor.Redact(ex.Message), Color.Firebrick);
            }
            finally
            {
                if (SameRequest()) { Refresh(); UpdateNavigationState(); }
            }
        }
        check.Click += async (_, _) => await BusyAsync(check, Inspect);
        return (Invalidate, Inspect);
    }

    private async Task<bool> EnsureDatabasePlacementAsync(CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        if (_profile.BuildMode == "Fast Local Test") return true;
        // Review uses the same provider placement validation as CLI, with no
        // duplicate settings dialog. A result for stale profile data is rejected.
        var owner=_profile;
        var snapshot=owner.SnapshotForHealth();
        var fingerprint=_sql.Connections.Fingerprint(owner);
        try
        {
            RequireCurrentSqliteInstallConsent(owner);
            var placement=ClassicWorkflow
                ?await _deployment.RequireClassicDatabaseAsync(snapshot,ct)
                :await DatabaseLifecycle.RequirePlacementAsync(snapshot,_sql,ct);
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(owner,_profile)||fingerprint!=_sql.Connections.Fingerprint(owner)||
                snapshot.DatabaseMode!=owner.DatabaseMode||snapshot.DatabaseProvider!=owner.DatabaseProvider||
                snapshot.ExternalConnectionTarget!=owner.ExternalConnectionTarget||snapshot.ConnectionStringName!=owner.ConnectionStringName||snapshot.DatabaseFilePath!=owner.DatabaseFilePath||
                snapshot.DatabaseCreationPolicy!=owner.DatabaseCreationPolicy||
                snapshot.DatabaseCreationDirectory!=owner.DatabaseCreationDirectory||
                snapshot.DatabaseCreationName!=owner.DatabaseCreationName||snapshot.DatabaseCreationInstance!=owner.DatabaseCreationInstance)
                throw new InvalidOperationException("Database selection changed during placement inspection.");
            AppendLog("[DATABASE] "+placement.Detail);
            return true;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Database placement check failed: "+SecretRedactor.Redact(ex.Message),ex);
        }
    }

}
