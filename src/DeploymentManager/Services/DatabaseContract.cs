using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

public static class DatabaseContract
{
    public const string SqlServer="SQL Server", Local="Local Database", None="No Database", Unknown="Unknown", External="Other provider";
    public sealed record Detection(string Mode,string Provider,string Key,string Name,string SuggestedFile,string Detail,string SqlInstance="",bool? IntegratedSecurity=null,string SqlUser="");
    public static bool NeedsSql(DeploymentProfile p)=>p.DatabaseMode==SqlServer;

    public static void ValidateMode(DeploymentProfile p)
    {
        if(p.DatabaseMode is not (SqlServer or Local or None or Unknown or External))throw new InvalidDataException("Unknown database mode value.");
        if(p.DatabaseMode!=External && p.DatabaseProvider is not ("" or "SqlServer" or "SQLite" or "Access"))throw new InvalidDataException("Unsupported database provider.");
        if(p.DatabaseMode==Local && p.DatabaseProvider is not ("SQLite" or "Access"))throw new InvalidDataException("Select SQLite or Access for a local database.");
        if(p.DatabaseMode==SqlServer&&p.DatabaseProvider is not ("" or "SqlServer"))
            throw new InvalidDataException("SQL Server mode conflicts with the selected provider.");
        if(p.ExternalConnectionTarget.Length>0) ValidateExternalTarget(p.DatabaseMode,p.DatabaseProvider,p.ExternalConnectionTarget);
        if(p.DatabaseMode==External && !IsProviderName(p.DatabaseProvider))throw new InvalidDataException("Enter the database provider invariant name.");
        if(p.DatabaseMode==None&&p.DatabaseProvider!="")
            throw new InvalidDataException("No Database mode requires an empty provider.");
    }

    private static bool Has(JsonElement element,string name,out JsonElement value)
    {
        value=default;
        if(element.ValueKind!=JsonValueKind.Object)return false;
        var found=element.EnumerateObject().Where(x=>x.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(found.Length>1)throw new InvalidDataException("Ambiguous configuration property: "+name);
        if(found.Length==0)return false;value=found[0].Value;return true;
    }
    private static string Read(JsonElement element,string name)=>Has(element,name,out var val)&&val.ValueKind==JsonValueKind.String?val.GetString()??"":"";
    private static JsonDocument ReadJson(string path)
    {
        return JsonDocument.Parse(SourceMetadata.ReadText(path,2*1024*1024),
            new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip,MaxDepth=32});
    }
    internal static bool IsProviderName(string value) => !string.IsNullOrWhiteSpace(value) &&
        Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9._-]{0,127}\z");
    internal static bool IsAccessEngine(string value) =>
        new[]{"Microsoft.ACE.OLEDB.12.0","Microsoft.ACE.OLEDB.16.0","Microsoft.Jet.OLEDB.4.0"}.Contains(value,StringComparer.OrdinalIgnoreCase);
    private static string Provider(string value)=>value.Trim().ToLowerInvariant() switch
    {
        "sqlserver" or "sql server" or "system.data.sqlclient" or "microsoft.data.sqlclient" =>"SqlServer",
        "sqlite" or "microsoft.data.sqlite" or "system.data.sqlite" =>"SQLite",
        "access" or "mdb" or "oledb" or "ace" or "jet" or "system.data.oledb" =>"Access",
        "none" or "no database" =>"None",
        "postgresql" or "npgsql"=>"Npgsql",
        "mysql" or "mysql.data.mysqlclient"=>"MySql.Data.MySqlClient",
        "odbc" or "system.data.odbc"=>"System.Data.Odbc",
        _=>IsProviderName(value.Trim()) ? value.Trim() : ""
    };
    private static bool FileExtensionMatches(string path,string provider)=>provider=="SQLite"?
        new[]{".db",".sqlite",".sqlite3",".db3"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase):
        new[]{".mdb",".accdb"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);
    private static string DataSource(DbConnectionStringBuilder cs)
    {
        foreach(var key in new[]{"Data Source","DataSource","Filename","File Name"})
            if(cs.TryGetValue(key,out var v))return Convert.ToString(v)??"";
        return "";
    }

    // Read only literal application-owned connection metadata. No external
    // configuration files, protected sections, transforms, or application code
    // are evaluated. Raw connection strings are never returned to the UI.
    private static void ReadWebConnections(string path,Dictionary<string,string> settings,
        Dictionary<string,string> providers)
    {
        using var input=new StringReader(SourceMetadata.ReadText(path,2*1024*1024));
        using var reader=XmlReader.Create(input,new XmlReaderSettings
        {
            DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=2*1024*1024
        });
        var root=XDocument.Load(reader).Root;
        if(root?.Name!="configuration")throw new InvalidDataException("Invalid web configuration root.");
        var sections=root.Elements("connectionStrings").ToArray();
        if(sections.Length>1)throw new InvalidDataException("Duplicate connectionStrings sections.");
        if(sections.Length==0)return;
        var section=sections[0];
        if(section.HasAttributes)throw new InvalidDataException("External or protected connectionStrings require manual review.");
        var local=new Dictionary<string,(string Value,string Provider)>(StringComparer.OrdinalIgnoreCase);
        foreach(var element in section.Elements())
        {
            if(element.Name=="clear"){local.Clear();continue;}
            if(element.Name=="remove")
            {
                var name=(string?)element.Attribute("name");
                if(string.IsNullOrWhiteSpace(name))throw new InvalidDataException("Invalid connectionStrings remove entry.");
                local.Remove(name);continue;
            }
            if(element.Name!="add")throw new InvalidDataException("Unsupported connectionStrings configuration.");
            var key=(string?)element.Attribute("name");
            var value=(string?)element.Attribute("connectionString");
            var provider=(string?)element.Attribute("providerName")??"";
            if(string.IsNullOrWhiteSpace(key)||value is null||!local.TryAdd(key,(value,provider)))
                throw new InvalidDataException("Invalid or duplicate web.config connection name.");
        }
        foreach(var entry in local)
        {
            // A JSON and XML declaration for the same key cannot be silently
            // merged or allowed to override one another.
            if(!settings.TryAdd(entry.Key,entry.Value.Value))
                throw new InvalidDataException("Conflicting JSON and XML connection declarations.");
            if(!string.IsNullOrWhiteSpace(entry.Value.Provider))
                providers.Add(entry.Key,entry.Value.Provider);
        }
    }

    // Only literal dependency identities in the selected startup graph.
    // Never infer a provider from comments, unrelated repository projects,
    // conditional MSBuild expressions or an external project reference.
    private static HashSet<string> ReadProviderDependencies(string root,string? startup)
    {
        var result=new HashSet<string>(StringComparer.Ordinal);
        if(string.IsNullOrWhiteSpace(startup))return result;
        var pending=new Queue<string>();pending.Enqueue(startup);
        var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string identity)
        {
            var id=identity.Split(',')[0].Trim();
            bool Matches(string prefix)=>id.Equals(prefix,StringComparison.OrdinalIgnoreCase)||
                id.StartsWith(prefix+".",StringComparison.OrdinalIgnoreCase);
            if(Matches("Microsoft.EntityFrameworkCore.SqlServer")||Matches("Microsoft.Data.SqlClient")||Matches("System.Data.SqlClient"))
                result.Add("SqlServer");
            if(Matches("Microsoft.EntityFrameworkCore.Sqlite")||Matches("Microsoft.Data.Sqlite")||Matches("System.Data.SQLite"))
                result.Add("SQLite");
            if(Matches("System.Data.OleDb"))result.Add("System.Data.OleDb");
            if(Matches("Npgsql"))result.Add("Npgsql");
            if(Matches("MySqlConnector"))result.Add("MySqlConnector");
            if(Matches("MySql.Data"))result.Add("MySql.Data.MySqlClient");
            if(Matches("Oracle.ManagedDataAccess"))result.Add("Oracle.ManagedDataAccess.Client");
            if(Matches("System.Data.Odbc"))result.Add("System.Data.Odbc");
        }
        while(pending.TryDequeue(out var path))
        {
            if(!visited.Add(path))continue;
            if(visited.Count>256)throw new IOException("Provider dependency inspection limit reached.");
            if(!DeploymentPathSafety.Contains(root,path)||!SourceMetadata.OptionalFile(path))
                throw new IOException("Provider dependency project is outside the selected source or missing.");
            using var input=new StringReader(SourceMetadata.ReadText(path,2*1024*1024));
            using var reader=XmlReader.Create(input,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
            var xml=XDocument.Load(reader).Root;
            if(xml?.Name.LocalName!="Project")throw new InvalidDataException("Invalid provider dependency project metadata.");
            foreach(var item in xml.Descendants().Where(x=>x.Name.LocalName is "PackageReference" or "Reference" or "ProjectReference"))
            {
                if(item.AncestorsAndSelf().Any(x=>x.Attributes().Any(a=>a.Name.LocalName=="Condition")||x.Name.LocalName is "Choose" or "When" or "Otherwise"))
                    continue;
                var include=(string?)item.Attribute("Include");
                if(string.IsNullOrWhiteSpace(include)||include.IndexOfAny(new[]{'$','@','%','*','?',';'})>=0)continue;
                if(item.Name.LocalName!="ProjectReference"){Add(include);continue;}
                var relative=include.Replace('\\',Path.DirectorySeparatorChar).Replace('/',Path.DirectorySeparatorChar);
                if(Path.IsPathRooted(relative)||relative.Contains(':'))continue;
                var full=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!,relative));
                if(!DeploymentPathSafety.Contains(root,full)||WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root,full)))
                    continue;
                if(SourceMetadata.OptionalFile(full))pending.Enqueue(full);
            }
            // Legacy NuGet package metadata is literal XML, not an installer.
            var packages=Path.Combine(Path.GetDirectoryName(path)!,"packages.config");
            if(SourceMetadata.OptionalFile(packages))
            {
                using var packageInput=new StringReader(SourceMetadata.ReadText(packages,2*1024*1024));
                using var packageReader=XmlReader.Create(packageInput,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
                var packageRoot=XDocument.Load(packageReader).Root;
                if(packageRoot?.Name.LocalName!="packages")throw new InvalidDataException("Invalid legacy package metadata.");
                foreach(var package in packageRoot.Elements().Where(x=>x.Name.LocalName=="package"))
                    Add((string?)package.Attribute("id")??"");
            }
        }
        return result;
    }

    private static void ReadSettings(string directory, Dictionary<string,string> settings, Dictionary<string,string> providers)
    {
        foreach(var name in new[]{"appsettings.json","appsettings.Production.json"})
        {
            var path=Path.Combine(directory,name);
            if(!SourceMetadata.OptionalFile(path))continue;
            using var doc=ReadJson(path);
            if(doc.RootElement.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Application settings must be an object.");
            if(!Has(doc.RootElement,"ConnectionStrings",out var strings))continue;
            if(strings.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("ConnectionStrings must be an object.");
            var entries=strings.EnumerateObject().ToArray();
            if(entries.GroupBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()>1))
                throw new InvalidDataException("Duplicate connection string keys.");
            foreach(var property in entries)
            {
                if(property.Value.ValueKind!=JsonValueKind.String)
                    throw new InvalidDataException("Non-string connection setting.");
                settings[property.Name]=property.Value.GetString()??"";
            }
        }
        var webConfig=Path.Combine(directory,"web.config");
        if(SourceMetadata.OptionalFile(webConfig))ReadWebConnections(webConfig,settings,providers);
    }

    internal static Dictionary<string,string> Connections(DeploymentProfile profile, string? folder = null)
    {
        if (folder == null)
        {
            folder = profile.BuildMode == "Prepared IIS Publish" ? profile.ReadyPublishFolder : profile.SourceFolder;
            if (profile.BuildMode != "Prepared IIS Publish" && !string.IsNullOrWhiteSpace(profile.ApiProjectPath))
            {
                var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
                if (!DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(folder), project))
                    throw new IOException("Startup project is outside the selected source.");
                folder = Path.GetDirectoryName(project)!;
            }
        }
        var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        ReadSettings(DeploymentPathSafety.Normalize(folder), values, new(StringComparer.OrdinalIgnoreCase));
        return values;
    }

    internal static string SelectedConnection(DeploymentProfile profile, string? folder = null, bool verifyPublished = false)
    {
        if (!Connections(profile,folder).TryGetValue(profile.ConnectionStringName,out var value))
            throw new IOException("Selected connection key is missing or empty.");
        if (profile.DatabaseMode==External && profile.ExternalConnectionTarget.Length>0)
        {
            ValidateExternalTarget(profile.DatabaseMode,profile.DatabaseProvider,profile.ExternalConnectionTarget);
            if (verifyPublished && !string.Equals(value,profile.ExternalConnectionTarget,StringComparison.Ordinal))
                throw new IOException("Published external connection differs from the selected target.");
            return profile.ExternalConnectionTarget;
        }
        if(string.IsNullOrWhiteSpace(value))throw new IOException("Selected connection is empty.");
        return value;
    }

    public static Detection Detect(string root,string? project,string? selectedKey=null)
    {
        var unknown=new Detection(Unknown,"","","","","No authoritative database declaration; select the database type explicitly. An empty connection string is not proof of no database.");
        if(!Directory.Exists(root))return unknown;
        try
        {
            root=DeploymentPathSafety.Normalize(Path.GetFullPath(root));
            if(!string.IsNullOrWhiteSpace(project))
            {
                project=Path.GetFullPath(project);
                if(!DeploymentPathSafety.Contains(root,project)||!SourceMetadata.OptionalFile(project))
                    return unknown with{Detail="Selected startup project is unavailable or outside the selected source."};
            }
            string declared="",declaredKey="",declaredFile="";
            var manifest=Path.Combine(root,"deployment.manifest.json");
            if(SourceMetadata.OptionalFile(manifest))
            {
                using var doc=ReadJson(manifest);
                if(doc.RootElement.ValueKind!=JsonValueKind.Object||
                    !Has(doc.RootElement,"schemaVersion",out var schema)||schema.ValueKind!=JsonValueKind.Number||
                    !schema.TryGetInt32(out var schemaNumber)||schemaNumber!=1)
                    return unknown with{Detail="Unsupported database manifest schema."};
                if(Has(doc.RootElement,"database",out var database))
                {
                    if(database.ValueKind!=JsonValueKind.Object)return unknown with{Detail="Invalid database manifest."};
                    declared=Provider(Read(database,"provider"));declaredKey=Read(database,"connectionStringName");
                    if(declared.Length==0)return unknown with{Detail="Unrecognized database provider in manifest."};
                    if(declared=="SQLite" && Has(database,"initialization",out var initialization) && initialization.ValueKind==JsonValueKind.Object)
                    {
                        var relative=Read(initialization,"relativeFile");
                        if(!Path.IsPathRooted(relative) && !relative.Contains(':') && FileExtensionMatches(relative,"SQLite")) declaredFile=Path.GetFileName(relative);
                    }
                }
            }
            var directory=string.IsNullOrWhiteSpace(project)?root:Path.GetDirectoryName(Path.GetFullPath(project))??root;
            var settings=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var providers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            // Only inspect the selected startup directory (or selected publish/
            // website root). Repository-level settings are not automatically
            // inherited by a nested ASP.NET startup application.
            ReadSettings(directory,settings,providers);
            if(declaredKey.Length>0&&settings.Count>0&&!settings.ContainsKey(declaredKey))
                return unknown with{Detail="Declared connection key is missing from selected startup configuration."};
            if (!string.IsNullOrWhiteSpace(selectedKey))
            {
                if (declaredKey.Length > 0 && !declaredKey.Equals(selectedKey,StringComparison.OrdinalIgnoreCase))
                    return unknown with { Detail = "Selected key conflicts with the deployment manifest." };
                declaredKey = selectedKey;
            }
            var dependencies=ReadProviderDependencies(root,project);
            var sqlDependency=dependencies.Contains("SqlServer");
            var sqliteDependency=dependencies.Contains("SQLite");
            var accessDependency=dependencies.Contains("System.Data.OleDb");
            var found=new List<Detection>();
            var configuredCount=0;
            foreach(var entry in settings)
            {
                if(declaredKey.Length>0&&!entry.Key.Equals(declaredKey,StringComparison.OrdinalIgnoreCase))continue;
                if(string.IsNullOrWhiteSpace(entry.Value))continue;
                configuredCount++;
                var cs=new DbConnectionStringBuilder{ConnectionString=entry.Value};
                var explicitProvider="";
                if(providers.TryGetValue(entry.Key,out var providerName))
                {
                    explicitProvider=Provider(providerName);
                    if(providerName.Equals("System.Data.OleDb",StringComparison.OrdinalIgnoreCase) &&
                        (!cs.TryGetValue("Provider",out var engine) || !IsAccessEngine(Convert.ToString(engine)??"")))
                        explicitProvider="System.Data.OleDb";
                    if(explicitProvider.Length==0)
                        return unknown with{Detail="Unsupported explicit database provider; review the connection configuration."};
                    if(declared.Length>0&&declared!=explicitProvider)
                        return unknown with{Detail="Declared database provider conflicts with web.config providerName."};
                }
                var other = explicitProvider.Length > 0 ? explicitProvider : declared;
                if (other.Length == 0 && cs.ContainsKey("DSN")) other = "System.Data.Odbc";
                if (other.Length == 0 && dependencies.Count == 1 && !accessDependency) other = dependencies.Single();
                if (other.Length > 0 && other is not ("None" or "SqlServer" or "SQLite" or "Access"))
                {
                    found.Add(new(External,other,entry.Key,"","","External database provider declared: "+other));
                    continue;
                }
                var fileKeys=cs.Keys.Cast<string>().Count(k=>new[]{"Data Source","DataSource","Filename","File Name"}.Contains(k,StringComparer.OrdinalIgnoreCase));
                if(fileKeys>1)return unknown with{Detail="Ambiguous data-source aliases in a configured connection string."};
                var data=DataSource(cs);
                // A SQL catalog/SQL authentication is stronger evidence than a
                // data-source suffix (a SQL Server hostname can end in .db).
                var sqlMarkers=new[]{"Initial Catalog","Database","Integrated Security","Trusted_Connection","User ID","UID","Server","Address","Addr","Network Address"}
                    .Any(k=>cs.ContainsKey(k));
                var isAccess=cs.TryGetValue("Provider",out var provider)&&Convert.ToString(provider) is string p&&
                    IsAccessEngine(p);
                var sqlSpecific=new[]{"Initial Catalog","Integrated Security","Trusted_Connection"}
                    .Any(k=>cs.ContainsKey(k));
                if(isAccess)
                {
                    if(explicitProvider is not ("" or "Access"))
                        return unknown with{Detail="Explicit provider conflicts with the Access connection."};
                    if(FileExtensionMatches(data,"Access"))
                        found.Add(new(Local,"Access",entry.Key,"",data,"Access/Jet/ACE file connection detected."));
                }
                else if((explicitProvider is "" or "SQLite") && !sqlMarkers&&FileExtensionMatches(data,"SQLite"))
                {
                    if(explicitProvider=="SQLite"||declared=="SQLite"||sqliteDependency||
                        new[]{".sqlite",".sqlite3"}.Contains(Path.GetExtension(data),StringComparer.OrdinalIgnoreCase))
                        found.Add(new(Local,"SQLite",entry.Key,"",data,"SQLite provider and file connection detected."));
                    // A file-shaped connection must not fall through to the SQL
                    // parser, which also accepts a Data Source parameter.
                }
                else if(explicitProvider=="SqlServer"||(explicitProvider.Length==0&&(declared=="SqlServer"||sqlDependency||
                    (declared.Length==0&&!sqliteDependency&&!accessDependency&&sqlSpecific))))
                {
                    try
                    {
                        var sql=new SqlConnectionStringBuilder(entry.Value);
                        if(!string.IsNullOrWhiteSpace(sql.DataSource))
                            found.Add(new(SqlServer,"SqlServer",entry.Key,sql.InitialCatalog,"","SQL Server connection detected.",sql.DataSource,sql.IntegratedSecurity,sql.UserID));
                    }
                    catch(ArgumentException){ }
                }
            }
            if(declared=="None")
                return found.Count==0&&settings.Count==0&&dependencies.Count==0?
                    new(None,"","","","","Explicit manifest declares no database."):unknown with{Detail="No-database declaration conflicts with connection or provider evidence."};
            if(configuredCount>1)return unknown with{Detail="Multiple configured database connections; select the intended connection key explicitly."};
            if(found.Count==1&&(declared.Length==0||found[0].Provider==declared))return found[0];
            if(found.Count>1)return unknown with{Detail="Multiple possible database connections; select the intended connection key explicitly."};
            if(found.Count==1&&declared.Length>0&&found[0].Provider!=declared)
                return unknown with{Detail="Declared database provider conflicts with the configured connection; resolve the contradiction."};
            if(configuredCount>0)return unknown with{Detail="The configured connection could not be matched to a supported database provider; review its declaration."};
            if(declared=="SqlServer"&&declaredKey.Length>0)return new(SqlServer,"SqlServer",declaredKey,"","","SQL Server declared by manifest; connection details must be supplied.");
            if((declared is "SQLite" or "Access")&&declaredKey.Length>0)
                return new(Local,declared,declaredKey,"",declaredFile,"Local database declared by manifest; select the real database file.");
            // A single provider dependency can guide first installation, but
            // an empty configuration is never proof of an existing database.
            var suggestedKey=settings.Count==1?settings.Keys.Single():"";
            if(declaredKey.Length>0 && declared.Length>0 && declared is not ("SqlServer" or "SQLite" or "Access" or "None"))
                return new(External,declared,declaredKey,"","","Provider declared; verify an existing named connection.");
            if(declared.Length>0)
                return unknown with{Detail="Explicit provider declaration lacks a usable connection key; do not infer a different provider."};
            if(dependencies.Count>1)
            {
                var names = dependencies.Select(p => p == "SqlServer" ? "SQL Server" : p).Order(StringComparer.Ordinal);
                return unknown with { Detail = "Source references " + string.Join(", ", names) + ". No active provider is declared." };
            }
            if(sqlDependency&&!sqliteDependency&&!accessDependency)
                return new(SqlServer,"SqlServer",suggestedKey,"","","SQL Server dependency detected; connection and database must be established.");
            if(sqliteDependency&&!sqlDependency&&!accessDependency)
                return new(Local,"SQLite",suggestedKey,"","","SQLite dependency detected; select the database file and confirm schema initialization if necessary.");
            if(accessDependency&&!sqlDependency&&!sqliteDependency)
                return new(External,"System.Data.OleDb",suggestedKey,"","","OLE DB dependency detected; select the actual driver and connection.");
            if(dependencies.Count==1)return new(External,dependencies.Single(),suggestedKey,"","","Provider dependency detected. Verify the selected connection.");
            return unknown;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or XmlException or ArgumentException or InvalidOperationException)
        {return unknown with{Detail="Database configuration could not be established: "+ex.GetType().Name};}
    }

    public static void AdoptDetection(DeploymentProfile p,Detection d,string source,bool preserve)
    {
        if(preserve && (p.DatabaseSelectionSource.Length==0||p.DatabaseSelectionSource==source) && p.DatabaseMode!=Unknown)return;
        p.SqlPassword="";p.SqlCredentialConfigured=false;
        p.ExternalConnectionTarget="";
        p.DatabaseMode=d.Mode;p.DatabaseProvider=d.Provider;p.ConnectionStringName=d.Key;p.DatabaseName=d.Name;
        p.DatabaseFilePath="";p.DatabaseCreationPolicy="";p.DatabaseCreationDirectory="";p.DatabaseCreationInstance="";p.DatabaseCreationName="";
        p.DatabaseSelectionSource=source;
        if(d.Mode==SqlServer)
        {
            p.SqlInstance=d.SqlInstance;
            p.UseWindowsAuthentication=d.IntegratedSecurity??true;
            p.SqlUserName=d.SqlUser;
        }
        if(d.Mode==Local&&Path.IsPathFullyQualified(d.SuggestedFile))p.DatabaseFilePath=d.SuggestedFile;
        if(d.Mode!=SqlServer){p.SqlInstance="";p.DatabaseName="";p.SqlUserName="";p.UseWindowsAuthentication=true;}
    }
    internal static void ValidateExternalTarget(string mode,string provider,string value)
    {
        if(mode!=External)throw new IOException("An external connection override requires Other provider mode.");
        var cs=new DbConnectionStringBuilder{ConnectionString=value};
        string[] fields=provider switch
        {
            "System.Data.Odbc" => ["DSN"],
            "Npgsql" => ["Host","Port","Database"],
            "MySqlConnector" or "MySql.Data.MySqlClient" => ["Server","Port","Database"],
            _ => []
        };
        var endpoint=fields.FirstOrDefault();
        if(endpoint is null || !cs.ContainsKey(endpoint) ||
            cs.Keys.Cast<string>().Any(k=>!fields.Contains(k,StringComparer.OrdinalIgnoreCase)) ||
            cs.Values.Cast<object>().Any(v=>!Regex.IsMatch(Convert.ToString(v)??"", @"\A[\p{L}\p{N}_.: -]{1,253}\z")))
            throw new IOException("Store only a DSN, or a server, port and database. For credentials and additional options, use the named application connection.");
        if(cs.TryGetValue("Port",out var port)&&(!int.TryParse(Convert.ToString(port),out var n)||n is <1 or >65535))
            throw new IOException("Invalid database port.");
    }

    internal static void ImportTarget(DeploymentProfile profile,string value)
    {
        if (profile.DatabaseMode==SqlServer)
        {
            var sql=new SqlConnectionStringBuilder(value);
            if(string.IsNullOrWhiteSpace(sql.DataSource)||string.IsNullOrWhiteSpace(sql.InitialCatalog)||
                !string.IsNullOrEmpty(sql.AttachDBFilename)||sql.UserInstance)
                throw new IOException("Enter an existing server and named catalog without a file attachment.");
            profile.SqlInstance=sql.DataSource;profile.DatabaseName=sql.InitialCatalog;
            profile.UseWindowsAuthentication=sql.IntegratedSecurity;
            profile.SqlUserName=sql.IntegratedSecurity ? "" : sql.UserID;
            profile.SqlPassword=sql.IntegratedSecurity ? "" : sql.Password;
            profile.SqlCredentialConfigured = !sql.IntegratedSecurity && sql.ShouldSerialize("Password");
        }
        else
        {
            var cs=new DbConnectionStringBuilder{ConnectionString=value};
            var file=DataSource(cs);
            if(!FileExtensionMatches(file,profile.DatabaseProvider)||!Path.IsPathFullyQualified(file))
                throw new IOException("The connection must name an absolute database file of the selected type.");
            if(profile.DatabaseProvider=="Access" && (!cs.TryGetValue("Provider",out var engine)||!IsAccessEngine(Convert.ToString(engine)??"")))
                throw new IOException("Select the ACE or Jet Access provider.");
            profile.DatabaseFilePath=file;
        }
        // An imported target never inherits a prior authorization to create a database.
        profile.DatabaseCreationPolicy=profile.DatabaseCreationDirectory=profile.DatabaseCreationName=profile.DatabaseCreationInstance="";
    }

    public static void CopySelection(DeploymentProfile from,DeploymentProfile to)
    {
        to.UseWindowsAuthentication=from.UseWindowsAuthentication;
        to.SqlUserName=from.SqlUserName;to.SqlPassword=from.SqlPassword;to.SqlCredentialConfigured=from.SqlCredentialConfigured;
        to.ExternalConnectionTarget=from.ExternalConnectionTarget;
        to.DatabaseMode=from.DatabaseMode;to.DatabaseProvider=from.DatabaseProvider;to.ConnectionStringName=from.ConnectionStringName;
        to.DatabaseName=from.DatabaseName;to.SqlInstance=from.SqlInstance;to.DatabaseFilePath=from.DatabaseFilePath;
        to.DatabaseCreationDirectory=from.DatabaseCreationDirectory;to.DatabaseCreationPolicy=from.DatabaseCreationPolicy;
        to.DatabaseCreationName=from.DatabaseCreationName;to.DatabaseCreationInstance=from.DatabaseCreationInstance;to.DatabaseSelectionSource=from.DatabaseSelectionSource;
    }
    public static void RequireSelection(DeploymentProfile p)
    {
        ValidateMode(p);
        if(p.DatabaseMode==Unknown)throw new InvalidOperationException("Database type is Unknown. Choose SQL Server, Local Database or No Database in Database / Connection Settings.");
        if (NeedsSql(p) && new[]{"master","tempdb","model","msdb","distribution"}.Contains(p.DatabaseName.Trim(),StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select an application database outside the SQL Server system catalogs.");
        if(NeedsSql(p)&&string.IsNullOrWhiteSpace(p.DatabaseName))throw new InvalidOperationException("SQL Server database name is required.");
        if(NeedsSql(p)&&p.DatabaseSelectionSource.Length>0&&string.IsNullOrWhiteSpace(p.ConnectionStringName))
            throw new InvalidOperationException("Select the exact SQL Server connection string name; new projects must use a declared key.");
        if(p.DatabaseMode is (Local or External)&&string.IsNullOrWhiteSpace(p.ConnectionStringName))throw new InvalidOperationException("Select the exact connection string key for the local database.");
        if(p.DatabaseMode==None&&(!string.IsNullOrWhiteSpace(p.DatabaseName)||!string.IsNullOrWhiteSpace(p.SqlInstance)||!string.IsNullOrWhiteSpace(p.DatabaseFilePath)))
            throw new InvalidOperationException("No Database is selected but database settings remain; clear them explicitly.");
    }
    public static string ValidateExternalDatabaseDirectory(DeploymentProfile p,string directory) =>
        ValidateDatabaseDirectory(p, directory, requireExisting: true);

    private static string ValidateDatabaseDirectory(DeploymentProfile p, string directory, bool requireExisting)
    {
        var full=DeploymentPathSafety.RequireExclusiveLocalTarget(directory);
        if(requireExisting && !Directory.Exists(full))throw new IOException("Choose an existing dedicated database directory. Grant the appropriate SQL service or application identity access; GWD will not grant broad permissions.");
        foreach(var other in new[]{p.SourceFolder,p.ReadyPublishFolder,p.WorkspaceRoot,p.DeploymentRepositoryFolder,p.HostingRoot,p.BackupRoot,p.ApplicationBackupRoot,p.RecoveryBackupRoot,p.DatabaseBackupRoot}.Where(x=>!string.IsNullOrWhiteSpace(x)))
            DeploymentPathSafety.RequireSeparate(full,other);
        return full;
    }
    public static string ValidateLocalFileSelection(DeploymentProfile p)
    {
        RequireSelection(p);
        if(p.DatabaseMode!=Local)throw new InvalidOperationException("Local database mode required.");
        if(!Path.IsPathFullyQualified(p.DatabaseFilePath))throw new IOException("Choose an absolute local database file location.");
        var file=DeploymentPathSafety.Normalize(p.DatabaseFilePath);
        var directory = Path.GetDirectoryName(file)!;
        if (!Directory.Exists(directory) && p.DatabaseProvider == "SQLite" && p.DatabaseCreationPolicy == "Application initializes" &&
            SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(p), p) is string relative)
        {
            ValidateDatabaseDirectory(p, directory, requireExisting: false);
            SqliteStartupInitialization.ValidatePlacement(p, file, relative);
        }
        else ValidateExternalDatabaseDirectory(p, directory);
        if(!FileExtensionMatches(file,p.DatabaseProvider)||Directory.Exists(file))throw new IOException("Database extension or file path is incompatible with its provider.");
        return file;
    }
    public static string RequireLocalFile(DeploymentProfile p) => CheckLocalFile(p,allowFirstInitialization:true);

    // HTTP health alone does not establish that the configured file exists.
    // Read-only structural evidence; schema, integrity and the app's actual
    // connection still require provider/application acceptance.
    public static string RequireExistingLocalFile(DeploymentProfile p) => CheckLocalFile(p,allowFirstInitialization:false);

    private static string CheckLocalFile(DeploymentProfile p,bool allowFirstInitialization)
    {
        var file=ValidateLocalFileSelection(p);
        FileAttributes attributes;
        try{attributes=File.GetAttributes(file);}
        catch(IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if(p.DatabaseProvider=="SQLite")
                foreach(var suffix in new[]{"-wal","-shm","-journal"})
                {
                    var sidecar=DeploymentPathSafety.Normalize(file+suffix);
                    try{_=File.GetAttributes(sidecar);}
                    catch(IOException missing) when(missing is FileNotFoundException or DirectoryNotFoundException){continue;}
                    throw new IOException("SQLite main database is missing but a sidecar remains. Recovery is required; no new database authorized.");
                }
            if(!allowFirstInitialization||p.DatabaseProvider!="SQLite"||p.DatabaseCreationPolicy!="Application initializes")
                throw new IOException("Database file does not exist. GWD never invents a database schema. An existing Access file or explicit application-owned SQLite initialization is required before startup; after startup the selected file must exist.");
            return file;
        }
        // Access denied or missing parent directories are not proof of absence.
        if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new IOException("Database path is not a regular file.");
        if(p.DatabaseProvider=="SQLite")
        {
            // The application may have opened a write handle. Reading just the
            // immutable format signature does not require exclusive access.
            using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            var header=new byte[16];
            if(input.Length<100)
                throw new IOException("Existing SQLite file has no complete database header.");
            try{input.ReadExactly(header);}
            catch(EndOfStreamException ex){throw new IOException("SQLite header could not be read.",ex);}
            if(!header.SequenceEqual(System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0")))
                throw new IOException("Existing file does not have a valid SQLite header.");
        }
        else if(new FileInfo(file).Length==0)
            throw new IOException("Existing Access database is empty.");
        return file;
    }

    internal static void RequireSqlConnectionTemplate(string existing)
    {
        if(string.IsNullOrWhiteSpace(existing))return; // explicit SQL template for first install
        try
        {
            var generic=new DbConnectionStringBuilder{ConnectionString=existing};
            var file=DataSource(generic);
            if((FileExtensionMatches(file,"SQLite")||FileExtensionMatches(file,"Access"))&&
                !new[]{"Initial Catalog","Database","Integrated Security","Trusted_Connection","User ID","UID","Server"}.Any(generic.ContainsKey))
                throw new IOException("File-shaped connection cannot be converted to SQL Server.");
            _=new SqlConnectionStringBuilder(existing);
        }
        catch(ArgumentException)
        {throw new IOException("Published connection is not a compatible SQL Server template; provider conversion is not supported.");}
    }

    public static string RewriteLocalConnection(string existing,DeploymentProfile p)
    {
        var path=RequireLocalFile(p);
        if(string.IsNullOrWhiteSpace(existing))throw new IOException("The named source connection is empty; a valid provider-specific template is required.");
        var cs=new DbConnectionStringBuilder{ConnectionString=existing};
        if(p.DatabaseProvider=="SQLite" && new[]{"Initial Catalog","Database","Integrated Security","Trusted_Connection","Server","Provider"}.Any(cs.ContainsKey))
            throw new IOException("The named source connection is not a compatible SQLite template; changing provider does not convert it.");
        if(p.DatabaseProvider=="Access"&&(!cs.TryGetValue("Provider",out var provider)||
            !IsAccessEngine(Convert.ToString(provider)??"")))
            throw new IOException("Access connection has no reviewed OLE DB provider.");
        var keys=cs.Keys.Cast<string>().Where(k=>new[]{"Data Source","DataSource","Filename","File Name"}.Contains(k,StringComparer.OrdinalIgnoreCase)).ToArray();
        if(keys.Length!=1)throw new IOException("Connection string does not contain one unambiguous file-path key.");
        if(!File.Exists(path)&&cs.TryGetValue("Mode",out var mode)&&
            !(Convert.ToString(mode)??"").Equals("ReadWriteCreate",StringComparison.OrdinalIgnoreCase))
            throw new IOException("SQLite connection mode does not allow creation of the selected missing file.");
        cs[keys[0]]=path;
        // Never synthesize credentials or change the application's schema/creation flags.
        return cs.ConnectionString;
    }
}
