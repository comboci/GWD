using System.Data.Common;
using System.Xml;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Data-only transform. Returns XML; it never writes the incoming source,
// creates a database, changes a provider or exposes connection-string values.
public static class ClassicDatabaseConfiguration
{
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;

    public static string Bind(string webConfig,DeploymentProfile profile)
    {
        DatabaseContract.RequireSelection(profile);
        DeploymentPathSafety.Normalize(webConfig);
        if(!File.Exists(webConfig)||new FileInfo(webConfig).Length is <1 or >2*1024*1024)
            throw new IOException("Classic web.config is missing or oversized.");
        try
        {
            using var reader=XmlReader.Create(webConfig,new XmlReaderSettings
                {DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=2*1024*1024});
            var doc=XDocument.Load(reader,LoadOptions.PreserveWhitespace);
            var root=doc.Root;
            if(root?.Name!="configuration"||doc.Descendants().Any(x=>x.Name.LocalName=="aspNetCore"))
                throw new IOException("Invalid or incompatible classic configuration.");
            if(root.Descendants("identity").Any(x=>x.HasAttributes&&
                !string.Equals((string?)x.Attribute("impersonate"),"false",StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Classic deployment requires application-pool identity; impersonation configuration must be reviewed separately.");
            var sections=root.Descendants("connectionStrings").ToArray();
            if(sections.Length>1||sections.Any(x=>x.Parent!=root||x.HasAttributes))
                throw new IOException("Nested, external, protected or ambiguous connectionStrings sections are unsupported.");
            var entries=sections.Length==0?Array.Empty<XElement>():sections[0].Elements().ToArray();
            if(entries.Any(x=>x.Name!="add"&&x.Name!="clear")||
                entries.Count(x=>x.Name=="clear")>1||
                entries.Any(x=>x.Name=="clear"&&(x.HasAttributes||x.HasElements))||
                entries.Skip(1).Any(x=>x.Name=="clear"))
                throw new IOException("Classic connectionStrings must use literal named entries and optional initial clear.");
            var adds=entries.Where(x=>x.Name=="add").ToArray();
            if(profile.DatabaseMode==DatabaseContract.None)
            {
                if(adds.Length!=0)throw new IOException("No Database conflicts with named classic connection strings.");
                return doc.ToString(SaveOptions.DisableFormatting);
            }
            if(adds.Any(x=>string.IsNullOrWhiteSpace((string?)x.Attribute("name"))) ||
                adds.GroupBy(x=>(string?)x.Attribute("name"),Names).Any(group=>group.Count()!=1))
                throw new IOException("Missing or duplicate classic connection name.");
            var connection=adds.SingleOrDefault(x=>Names.Equals((string?)x.Attribute("name"),profile.ConnectionStringName))
                ?? throw new IOException("Selected connection key is missing from classic web.config.");
            if(connection.HasElements||connection.Attributes().Any(a=>a.Name.LocalName is not ("name" or "connectionString" or "providerName")))
                throw new IOException("Unsupported classic connection entry.");
            var existing=(string?)connection.Attribute("connectionString");
            var provider=(string?)connection.Attribute("providerName")??"System.Data.SqlClient";
            if(string.IsNullOrWhiteSpace(existing))throw new IOException("A compatible nonempty provider-specific connection template is required.");
            string rewritten;
            if(profile.DatabaseMode==DatabaseContract.External)
            {
                if(!Names.Equals(provider,profile.DatabaseProvider))throw new IOException("Classic connection provider differs from selection.");
                if(profile.ExternalConnectionTarget.Length>0)connection.SetAttributeValue("connectionString",profile.ExternalConnectionTarget);
                return doc.ToString(SaveOptions.DisableFormatting);
            }
            if(DatabaseContract.NeedsSql(profile))
            {
                if(!profile.UseWindowsAuthentication||SqlServerService.LocalSaRecoveryInstance(profile.SqlInstance) is null||
                    !new[]{"System.Data.SqlClient","Microsoft.Data.SqlClient"}.Contains(provider,Names))
                    throw new IOException("Classic SQL requires a literal local SQL Server, Windows Authentication and matching SQL provider.");
                var cs=new DbConnectionStringBuilder{ConnectionString=existing};
                var forbidden=new[]{"AttachDbFilename","AttachDbFileName","Extended Properties","User Instance","UserInstance","Failover Partner",
                    "Authentication","Context Connection","Access Token","Provider","File Name","Filename"};
                if(forbidden.Any(cs.ContainsKey))throw new IOException("Classic SQL template uses an unsupported attachment, authentication or failover option.");
                // Validate SQL syntax using the supported SQL parser, but do
                // not serialize its newer defaults into System.Data.SqlClient.
                _=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(existing);
                var replace=new HashSet<string>(new[]{"Data Source","DataSource","Server","Address","Addr","Network Address","Initial Catalog","Database",
                    "Integrated Security","IntegratedSecurity","Trusted_Connection","User ID","User","UID","Password","Pwd","Persist Security Info"},Names);
                foreach(var key in cs.Keys.Cast<string>().Where(replace.Contains).ToArray())cs.Remove(key);
                cs["Data Source"]=profile.SqlInstance;cs["Initial Catalog"]=profile.DatabaseName;
                cs["Integrated Security"]=true;cs["Persist Security Info"]=false;
                rewritten=cs.ConnectionString;
                var verified=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(rewritten);
                if(!verified.IntegratedSecurity||verified.UserID.Length!=0||verified.Password.Length!=0||
                    verified.DataSource!=profile.SqlInstance||verified.InitialCatalog!=profile.DatabaseName)
                    throw new IOException("Bound SQL template did not match selected Windows identity and database.");
            }
            else
            {
                _=DatabaseContract.RequireExistingLocalFile(profile);
                if(profile.DatabaseProvider=="SQLite"&&!new[]{"System.Data.SQLite","Microsoft.Data.Sqlite"}.Contains(provider,Names))
                    throw new IOException("SQLite selection conflicts with the classic connection provider.");
                if(profile.DatabaseProvider=="Access")
                {
                    if(!Names.Equals(provider,"System.Data.OleDb"))throw new IOException("Access requires System.Data.OleDb.");
                    var template=new DbConnectionStringBuilder{ConnectionString=existing};
                    if(!template.TryGetValue("Provider",out var ole)||!(Convert.ToString(ole)??"").StartsWith("Microsoft.ACE.OLEDB.",StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Classic x64 IIS requires an installed compatible ACE provider; Jet/other providers are not supported.");
                }
                rewritten=DatabaseContract.RewriteLocalConnection(existing,profile);
            }
            connection.SetAttributeValue("connectionString",rewritten);
            return doc.ToString(SaveOptions.DisableFormatting);
        }
        catch(Exception ex) when(ex is XmlException or ArgumentException or FormatException or InvalidOperationException)
        {throw new IOException("Classic connection template could not be validated ("+ex.GetType().Name+"). No connection values were reported.");}
    }
}
