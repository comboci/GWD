using System.Reflection;
using System.Text.Json;
using GenericWeb.DeploymentManager;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class V311ProfileCatalogTests
{
    internal static void Run(string root)
    {
        var data=new AppDataService();
        var legacy=Path.Combine(data.Root,"Projects");
        Directory.CreateDirectory(legacy);
        var write=typeof(WizardForm).GetMethod("WriteProjectProfileFile",BindingFlags.Static|BindingFlags.NonPublic)!;
        var storeType=typeof(AppDataService).Assembly.GetType("GenericWeb.DeploymentManager.Services.RecentProjectStore")!;
        var store=Activator.CreateInstance(storeType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,[data],null)!;
        object? Call(string name,params object?[] args)=>storeType.GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(store,args);
        object[] Entries()=>((System.Collections.IEnumerable)Call("List")!).Cast<object>().ToArray();
        string Value(object entry,string property)=>(string)entry.GetType().GetProperty(property)!.GetValue(entry)!;
        object Entry(string path)=>Entries().Single(x=>Value(x,"Path")==path);
        int passed=0;
        void Check(bool condition,string detail){if(!condition)throw new InvalidOperationException(detail);passed++;Console.WriteLine("PASS: "+detail);}
        void Reject(Action work,string detail){bool blocked=false;try{work();}catch(TargetInvocationException ex)when(ex.InnerException is IOException or ArgumentException or InvalidDataException){blocked=true;}Check(blocked,detail);}
        var normalizeRoot=typeof(WizardForm).GetMethod("NormalizeAutoHostingRoot",BindingFlags.Static|BindingFlags.NonPublic)!;
        var updateRoot=typeof(WizardForm).GetMethod("UpdateAutoHostingRootForApplicationName",BindingFlags.Static|BindingFlags.NonPublic)!;
        string Normalize(string hosting,string app)=>(string)normalizeRoot.Invoke(null,[hosting,app])!;
        string Update(string hosting,string previous,string next)=>(string)updateRoot.Invoke(null,[hosting,previous,next])!;
        Check(Normalize("","Fixture")==@"C:\inetpub\wwwroot\Fixture","New hosting root derives from selected application");
        Check(Update("","","Fixture")==@"C:\inetpub\wwwroot\Fixture","Blank project receives application-specific default root");
        foreach(var chosen in new[]{@"D:\Hosted\Fixture",@"D:\Hosted\WebApplication",@"C:\inetpub\wwwroot\NSPOfficeAutomation"})
        {
            Check(Normalize(chosen,"Other")==chosen,"Stored hosting path is not normalized into another target: "+chosen);
            Check(Update(chosen,"Fixture","Other")==chosen,"Source identity change preserves assigned hosting path: "+chosen);
        }
        DeploymentProfile Profile(string host,string site="FixtureSite")=>new(){ApplicationName="Fixture App",SiteName=site,AppPoolName="FixturePool",TargetHost=host,TargetMode="Local Server",
            SourceFolder=Path.Combine(root,"src"),HostingRoot=Path.Combine(root,"hosted"),DatabaseName="FixtureDb",DependencyResolutionMode="Hybrid"};
        void Write(string path,DeploymentProfile profile,bool locked=false)=>write.Invoke(null,[path,profile,locked]);
        var profile=Profile("localhost");
        var canonical=Path.Combine(data.Profiles,"Fixture-App.json");
        var old=Path.Combine(legacy,"Fixture App.json");
        Write(canonical,profile,true);
        var original=WorkspaceSynchronizer.Hash(canonical);
        var oldProfile=Profile(Environment.MachineName);oldProfile.HostingRoot=Path.Combine(root,"legacy-host");
        File.WriteAllText(old,JsonSerializer.Serialize(oldProfile));var oldHash=WorkspaceSynchronizer.Hash(old);
        File.SetLastWriteTimeUtc(canonical,DateTime.UtcNow.AddDays(-10));
        var entries=Entries();
        Check(entries.Length==1&&Value(entries[0],"Path")==canonical,"Legacy automatic snapshot and explicit profile unify into one row");
        Check(WorkspaceSynchronizer.Hash(canonical)==original&&!File.Exists(old),"Explicit profile retained without overwriting settings");
        var archive=Path.Combine(data.Root,"ProfileArchive");
        Check(Directory.EnumerateFiles(archive,"*.json",SearchOption.AllDirectories).Any(x=>WorkspaceSynchronizer.Hash(x)==oldHash),"Different legacy configuration preserved byte-for-byte in archive");
        Check(Value(entries[0],"Detail").Contains("Other saved settings archived"),"Differing settings explicitly reported");
        Check(data.Projects==data.Profiles&&data.ListManagedProjectProfiles().Count==1&&data.LoadProjectProfile("Fixture-App")?.HostingRoot==profile.HostingRoot,"GUI and CLI share managed catalog");
        Check(Entries().Length==1,"Migration idempotent on refresh");

        var remote=Profile("server-b");remote.TargetMode="Remote IIS Server";
        var remotePath=Path.Combine(legacy,"Remote.json");Write(remotePath,remote);
        var distinct=Profile("localhost","OtherSite");
        Write(Path.Combine(legacy,"OtherSite.json"),distinct);
        Check(Entries().Length==3,"Same application name on different server or site remains distinct");
        Check(!File.Exists(remotePath),"Legacy-only project moved into canonical catalog");
        var external=Path.Combine(root,"exported.json");Write(external,profile,true);
        Check((string)Call("Import",external)! == canonical&&Entries().Length==3&&File.Exists(external),"Identical import reuses managed project without deleting external file");
        var different=Profile("localhost");different.HostingRoot=Path.Combine(root,"different");
        Write(external,different,true);var externalHash=WorkspaceSynchronizer.Hash(external);
        Reject(()=>Call("Import",external),"Conflicting external import never overwrites canonical profile");
        Check(WorkspaceSynchronizer.Hash(external)==externalHash&&WorkspaceSynchronizer.Hash(canonical)==original,"Both import variants remain intact");

        var duplicatePath=Path.Combine(data.Profiles,"AnotherCopy.json");
        Reject(()=>Call("Save",duplicatePath,profile,true,null),"New duplicate save blocked by deployment identity");
        Check(!File.Exists(duplicatePath),"Rejected duplicate save creates no file");
        var updated=Profile("localhost");
        updated.LocalBuildConfiguration="Debug";
        updated.CreateBackupBeforeDeployment=true;
        updated.BackgroundCleanupAfterSuccess=true;
        updated.DependencyResolutionMode="Neutral";
        updated.OfflineBuild=true; // derived field canonicalizes on persistence
        Call("Save",canonical,updated,true,original);
        Check(Entries().Length==3&&data.LoadProjectProfile("Fixture-App")?.DependencyResolutionMode=="Neutral",
            "Verified explicit overwrite accepts changed global settings without creating a duplicate");
        Check(data.LoadProjectProfile("Fixture-App")?.OfflineBuild==false,"Derived offline flag canonicalized");
        Reject(()=>Call("Save",canonical,profile,true,original),"Stale overwrite still blocked");
        original=WorkspaceSynchronizer.Hash(canonical);
        var row=Entry(canonical);
        var renamed=(string)Call("Rename",row,"Renamed fixture")!;
        Check(!File.Exists(canonical)&&File.Exists(renamed)&&WorkspaceSynchronizer.Hash(renamed)==original,"Rename changes only profile filename and preserves bytes");
        Check(data.LoadProjectProfile("Renamed fixture")?.ApplicationName==profile.ApplicationName,"Renamed CLI selector preserves application identity");
        var stale=Entry(renamed);File.AppendAllText(renamed,Environment.NewLine);
        Reject(()=>Call("Delete",stale),"Concurrent edit blocks stale delete");
        var fresh=Entry(renamed);
        var archiveBeforeDelete=Directory.EnumerateFiles(archive,"*",SearchOption.AllDirectories).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        var source=Path.Combine(root,"src");var hosted=Path.Combine(root,"hosted");Directory.CreateDirectory(source);Directory.CreateDirectory(hosted);
        File.WriteAllText(Path.Combine(source,"source.txt"),"keep");File.WriteAllText(Path.Combine(hosted,"published.txt"),"keep");
        Call("Delete",fresh);
        Check(!File.Exists(renamed),"Delete permanently removes the selected managed profile");
        Check(archiveBeforeDelete.SequenceEqual(Directory.EnumerateFiles(archive,"*",SearchOption.AllDirectories).OrderBy(x=>x,StringComparer.Ordinal)),
            "Delete creates no archive or usage copy");
        Check(Entries().Length==2&&data.LoadProjectProfile("Renamed fixture")==null,"Deleted profile does not return on refresh or CLI lookup");
        Check(File.Exists(Path.Combine(source,"source.txt"))&&File.Exists(Path.Combine(hosted,"published.txt"))&&File.Exists(external),"Source, deployed files and external exports unchanged");
        Write(Path.Combine(legacy,"invalid.json"),profile);File.WriteAllText(Path.Combine(legacy,"invalid.json"),"{bad");
        var malformed=WorkspaceSynchronizer.Hash(Path.Combine(legacy,"invalid.json"));
        Check(Entries().Length==2&&Directory.EnumerateFiles(Path.Combine(archive,"InvalidLegacy"),"*.json",SearchOption.AllDirectories).Any(x=>WorkspaceSynchronizer.Hash(x)==malformed),"Invalid readable legacy file archived, never activated");
        Console.WriteLine($"{passed} V311 isolated profile catalog checks; no IIS or SQL operations.");
    }
}
