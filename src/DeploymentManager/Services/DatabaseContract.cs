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
    public const string SqlServer="SQL Server", Local="Local Database", None="No Database", Unknown="Unknown";
    public sealed record Detection(string Mode,string Provider,string Key,string Name,string SuggestedFile,string Detail,string SqlInstance="",bool? IntegratedSecurity=null,string SqlUser="");
    public static bool NeedsSql(DeploymentProfile p)=>p.DatabaseMode==SqlServer;

    public static void ValidateMode(DeploymentProfile p)
    {
        if(p.DatabaseMode is not (SqlServer or Local or None or Unknown))throw new InvalidDataException("Unknown database mode value.");
        if(p.DatabaseProvider is not ("" or "SqlServer" or "SQLite" or "Access"))throw new InvalidDataException("Unsupported database provider.");
        if(p.DatabaseMode==Local && p.DatabaseProvider is not ("SQLite" or "Access"))throw new InvalidDataException("Select SQLite or Access for a local database.");
        if(p.DatabaseMode==SqlServer&&p.DatabaseProvider is not ("" or "SqlServer"))
            throw new InvalidDataException("SQL Server mode conflicts with the selected provider.");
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
    private static string Provider(string value)=>value.Trim().ToLowerInvariant() switch
    {
        "sqlserver" or "sql server" or "system.data.sqlclient" or "microsoft.data.sqlclient" =>"SqlServer",
        "sqlite" or "microsoft.data.sqlite" or "system.data.sqlite" =>"SQLite",
        "access" or "mdb" or "oledb" or "ace" or "jet" or "system.data.oledb" =>"Access",
        "none" or "no database" =>"None",
        _=>""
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
            if(Matches("System.Data.OleDb"))result.Add("Access");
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

    public static Detection Detect(string root,string? project)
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
            string declared="",declaredKey="";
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
                }
            }
            var directory=string.IsNullOrWhiteSpace(project)?root:Path.GetDirectoryName(Path.GetFullPath(project))??root;
            var settings=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var providers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            // Only inspect the selected startup directory (or selected publish/
            // website root). Repository-level settings are not automatically
            // inherited by a nested ASP.NET startup application.
            foreach(var name in new[]{"appsettings.json","appsettings.Production.json"})
            {
                var path=Path.Combine(directory,name);
                if(!SourceMetadata.OptionalFile(path))continue;
                using var doc=ReadJson(path);
                if(doc.RootElement.ValueKind!=JsonValueKind.Object)
                    return unknown with{Detail="Application settings must be an object."};
                if(!Has(doc.RootElement,"ConnectionStrings",out var strings))continue;
                if(strings.ValueKind!=JsonValueKind.Object)
                    return unknown with{Detail="ConnectionStrings must be an object; production override cannot be inferred."};
                var entries=strings.EnumerateObject().ToArray();
                if(entries.GroupBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()>1))
                    return unknown with{Detail="Duplicate case-insensitive connection string keys in application settings."};
                foreach(var property in entries)
                {
                    if(property.Value.ValueKind!=JsonValueKind.String)
                        return unknown with{Detail="Non-string connection setting requires explicit review; base values are not reused."};
                    settings[property.Name]=property.Value.GetString()??"";
                }
            }
            var webConfig=Path.Combine(directory,"web.config");
            if(SourceMetadata.OptionalFile(webConfig))ReadWebConnections(webConfig,settings,providers);
            if(declaredKey.Length>0&&settings.Count>0&&!settings.ContainsKey(declaredKey))
                return unknown with{Detail="Declared connection key is missing from selected startup configuration."};
            var dependencies=ReadProviderDependencies(root,project);
            var sqlDependency=dependencies.Contains("SqlServer");
            var sqliteDependency=dependencies.Contains("SQLite");
            var accessDependency=dependencies.Contains("Access");
            var found=new List<Detection>();
            var configuredCount=0;
            foreach(var entry in settings)
            {
                if(declaredKey.Length>0&&!entry.Key.Equals(declaredKey,StringComparison.OrdinalIgnoreCase))continue;
                if(string.IsNullOrWhiteSpace(entry.Value))continue;
                configuredCount++;
                var explicitProvider="";
                if(providers.TryGetValue(entry.Key,out var providerName))
                {
                    explicitProvider=Provider(providerName);
                    if(explicitProvider is not ("SqlServer" or "SQLite" or "Access"))
                        return unknown with{Detail="Unsupported explicit database provider; review the connection configuration."};
                    if(declared.Length>0&&declared!=explicitProvider)
                        return unknown with{Detail="Declared database provider conflicts with web.config providerName."};
                }
                var cs=new DbConnectionStringBuilder{ConnectionString=entry.Value};
                var fileKeys=cs.Keys.Cast<string>().Count(k=>new[]{"Data Source","DataSource","Filename","File Name"}.Contains(k,StringComparer.OrdinalIgnoreCase));
                if(fileKeys>1)return unknown with{Detail="Ambiguous data-source aliases in a configured connection string."};
                var data=DataSource(cs);
                // A SQL catalog/SQL authentication is stronger evidence than a
                // data-source suffix (a SQL Server hostname can end in .db).
                var sqlMarkers=new[]{"Initial Catalog","Database","Integrated Security","Trusted_Connection","User ID","UID","Server","Address","Addr","Network Address"}
                    .Any(k=>cs.ContainsKey(k));
                var isAccess=cs.TryGetValue("Provider",out var provider)&&Convert.ToString(provider) is string p&&
                    (p.Contains("ACE.OLEDB",StringComparison.OrdinalIgnoreCase)||p.Contains("Jet.OLEDB",StringComparison.OrdinalIgnoreCase));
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
                    if(explicitProvider=="SQLite"||declared=="SQLite"||sqliteDependency)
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
                return found.Count==0&&settings.Count==0&&!sqlDependency&&!sqliteDependency&&!accessDependency?
                    new(None,"","","","","Explicit manifest declares no database."):unknown with{Detail="No-database declaration conflicts with connection or provider evidence."};
            if(configuredCount>1)return unknown with{Detail="Multiple configured database connections; select the intended connection key explicitly."};
            if(found.Count==1&&(declared.Length==0||found[0].Provider==declared))return found[0];
            if(found.Count>1)return unknown with{Detail="Multiple possible database connections; select the intended connection key explicitly."};
            if(found.Count==1&&declared.Length>0&&found[0].Provider!=declared)
                return unknown with{Detail="Declared database provider conflicts with the configured connection; resolve the contradiction."};
            if(configuredCount>0)return unknown with{Detail="The configured connection could not be matched to a supported database provider; review its declaration."};
            if(declared=="SqlServer"&&declaredKey.Length>0)return new(SqlServer,"SqlServer",declaredKey,"","","SQL Server declared by manifest; connection details must be supplied.");
            if((declared is "SQLite" or "Access")&&declaredKey.Length>0)
                return new(Local,declared,declaredKey,"","","Local database declared by manifest; select the real database file.");
            // A single provider dependency can guide first installation, but
            // an empty configuration is never proof of an existing database.
            var suggestedKey=settings.Count==1?settings.Keys.Single():"";
            if(declared.Length>0)
                return unknown with{Detail="Explicit provider declaration lacks a usable connection key; do not infer a different provider."};
            if(sqlDependency&&!sqliteDependency&&!accessDependency)
                return new(SqlServer,"SqlServer",suggestedKey,"","","SQL Server dependency detected; connection and database must be established.");
            if(sqliteDependency&&!sqlDependency&&!accessDependency)
                return new(Local,"SQLite",suggestedKey,"","","SQLite dependency detected; select the database file and confirm schema initialization if necessary.");
            if(accessDependency&&!sqlDependency&&!sqliteDependency)
                return new(Local,"Access",suggestedKey,"","","Access dependency detected; select an existing database file.");
            return unknown;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or XmlException or ArgumentException or InvalidOperationException)
        {return unknown with{Detail="Database configuration could not be established: "+ex.GetType().Name};}
    }

    public static void AdoptDetection(DeploymentProfile p,Detection d,string source,bool preserve)
    {
        if(preserve && (p.DatabaseSelectionSource.Length==0||p.DatabaseSelectionSource==source) && p.DatabaseMode!=Unknown)return;
        p.SqlPassword="";p.SqlCredentialConfigured=false;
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
    public static void CopySelection(DeploymentProfile from,DeploymentProfile to)
    {
        to.DatabaseMode=from.DatabaseMode;to.DatabaseProvider=from.DatabaseProvider;to.ConnectionStringName=from.ConnectionStringName;
        to.DatabaseName=from.DatabaseName;to.SqlInstance=from.SqlInstance;to.DatabaseFilePath=from.DatabaseFilePath;
        to.DatabaseCreationDirectory=from.DatabaseCreationDirectory;to.DatabaseCreationPolicy=from.DatabaseCreationPolicy;
        to.DatabaseCreationName=from.DatabaseCreationName;to.DatabaseCreationInstance=from.DatabaseCreationInstance;to.DatabaseSelectionSource=from.DatabaseSelectionSource;
    }
    public static void RequireSelection(DeploymentProfile p)
    {
        ValidateMode(p);
        if(p.DatabaseMode==Unknown)throw new InvalidOperationException("Database type is Unknown. Choose SQL Server, Local Database or No Database in Database / Connection Settings.");
        if(NeedsSql(p)&&string.IsNullOrWhiteSpace(p.DatabaseName))throw new InvalidOperationException("SQL Server database name is required.");
        if(NeedsSql(p)&&p.DatabaseSelectionSource.Length>0&&string.IsNullOrWhiteSpace(p.ConnectionStringName))
            throw new InvalidOperationException("Select the exact SQL Server connection string name; new projects must use a declared key.");
        if(p.DatabaseMode==Local&&string.IsNullOrWhiteSpace(p.ConnectionStringName))throw new InvalidOperationException("Select the exact connection string key for the local database.");
        if(p.DatabaseMode==None&&(!string.IsNullOrWhiteSpace(p.DatabaseName)||!string.IsNullOrWhiteSpace(p.SqlInstance)||!string.IsNullOrWhiteSpace(p.DatabaseFilePath)))
            throw new InvalidOperationException("No Database is selected but database settings remain; clear them explicitly.");
    }
    public static string ValidateExternalDatabaseDirectory(DeploymentProfile p,string directory)
    {
        var full=DeploymentPathSafety.RequireExclusiveLocalTarget(directory);
        if(!Directory.Exists(full))throw new IOException("Choose an existing dedicated database directory. Grant the appropriate SQL service or application identity access; GWD will not grant broad permissions.");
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
        ValidateExternalDatabaseDirectory(p,Path.GetDirectoryName(file)!);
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
        catch(FileNotFoundException)
        {
            if(p.DatabaseProvider=="SQLite")
                foreach(var suffix in new[]{"-wal","-shm","-journal"})
                {
                    var sidecar=DeploymentPathSafety.Normalize(file+suffix);
                    try{_=File.GetAttributes(sidecar);}
                    catch(FileNotFoundException){continue;}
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
            !(Convert.ToString(provider)??"").Contains("OLEDB",StringComparison.OrdinalIgnoreCase)))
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
