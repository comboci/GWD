using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class GenericSourceDiscoveryTests
{
    internal static void Run(string root)
    {
        void Check(bool ok,string detail){if(!ok)throw new InvalidOperationException(detail);Console.WriteLine("PASS: "+detail);}
        void Write(string dir,string rel,string content){var file=Path.Combine(dir,rel);Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,content);}
        string web="<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
        var source=Path.Combine(root,"arbitrarily-named-application");
        Write(source,"backend/Entry.csproj",web);
        Write(source,"demo.sln","solution metadata");
        Write(source,"backend/appsettings.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=Demo;Integrated Security=true\"}}");
        Write(source,"backend/Properties/PublishProfiles/Test.pubxml","<Project/>");
        Write(source,"backend/Migrations/001.sql","SELECT 1;");
        Write(source,"docs/deployment.md","read only");
        Write(source,"backend/wwwroot/app.css","");
        Write(source,"backend/uploads/keep.txt","");
        Write(source,"tooling/package.json","{\"scripts\":{\"build\":\"echo tools\"}}");
        Write(source,"obj/Old.csproj",web);
        var initial=GenericSourceDiscovery.Inspect(source);
        Check(initial.Ready&&initial.WebProjects.Length==1&&initial.FrameworkMajor==10&&!initial.RequiresNode,"Unique web startup; unrelated npm tooling and obj excluded");
        Check(initial.Evidence["Solutions"].Length==1&&initial.Evidence["Publish profiles"].Length==1&&initial.Evidence["Migrations"].Length==1&&initial.Evidence["Static assets"].Length==1&&initial.Evidence["Persistent data candidates"].Length==1&&initial.Evidence["Documentation"].Length==1,"Read-only classified inventory");
        Write(source,"other/Second.csproj",web);
        var ambiguous=GenericSourceDiscovery.Inspect(source);
        Check(!ambiguous.Ready&&ambiguous.StartupProject is null&&ambiguous.WebProjects.Length==2,"Multiple startup projects cannot be guessed");
        Check(GenericSourceDiscovery.Inspect(source,Path.Combine(source,"other/Second.csproj")).Ready,"Explicit selection in standard source stage resolves ambiguity");
        Write(source,"ui/package.json","{\"scripts\":{\"build\":\"vite build\"}}");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"version\":\"1.0.0\",\"backend\":{\"project\":\"backend/Entry.csproj\"},\"frontend\":{\"root\":\"ui\"},\"database\":{\"provider\":\"SqlServer\",\"connectionStringName\":\"Primary\"}}");
        var declared=GenericSourceDiscovery.Inspect(source);
        Check(declared.Ready&&declared.RequiresNode&&declared.FrontendRoot==Path.Combine(source,"ui"),"Explicit sibling frontend and backend use generic contract");
        Check(GenericSourceDiscovery.IsDeclaredFrontend(source,declared.StartupProject!,declared.FrontendRoot!),"Build association can be revalidated without name");
        Check(!GenericSourceDiscovery.Inspect(source,Path.Combine(source,"other/Second.csproj")).Ready,"Saved startup cannot override declared backend silently");
        var d=DatabaseContract.Detect(source,declared.StartupProject);
        var p=new DeploymentProfile();
        DatabaseContract.AdoptDetection(p,d,source,false);
        Check(p.DatabaseName=="Demo"&&p.SqlInstance=="localhost"&&p.ConnectionStringName=="Primary","SQL target inferred from existing named connection without retaining raw credentials");
        Write(source,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=ProdDemo;Integrated Security=true\"}}");
        Check(DatabaseContract.Detect(source,declared.StartupProject).Name=="ProdDemo","Production configuration takes precedence");
        Write(source,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=ProdDemo;Integrated Security=true\",\"primary\":\"Server=localhost;Database=Other;Integrated Security=true\"}}");
        Check(DatabaseContract.Detect(source,declared.StartupProject).Mode==DatabaseContract.Unknown,"Conflicting duplicate connection keys fail closed");
        var rootWeb=Path.Combine(root,"another-unrelated-project");
        Write(rootWeb,"Renamed.csproj",web);
        Check(GenericSourceDiscovery.Inspect(rootWeb).Ready,"Root-level web project without index.html or special adapter recognized");
        Write(rootWeb,"deployment.manifest.json","{\"schemaVersion\":1,\"backend\":{\"project\":\"../escape.csproj\"}}");
        bool blocked=false;try{GenericSourceDiscovery.Inspect(rootWeb);}catch(InvalidDataException){blocked=true;}
        Check(blocked,"Manifest traversal rejected");
        var legacy=Path.Combine(root,"legacy-connection-metadata");
        var config=Path.Combine(legacy,"web.config");
        Write(legacy,"Legacy.csproj","<Project />");
        void Legacy(string connections)=>Write(legacy,"web.config","<configuration>"+connections+"</configuration>");
        DatabaseContract.Detection LegacyDetection()=>DatabaseContract.Detect(legacy,Path.Combine(legacy,"Legacy.csproj"));
        Legacy("""<connectionStrings><clear/><add name="Primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Initial Catalog=Legacy;Integrated Security=True"/></connectionStrings>""");
        var sql=LegacyDetection();
        Check(sql.Provider=="SqlServer"&&sql.Name=="Legacy"&&sql.SqlInstance=="localhost"&&sql.Key=="Primary","Legacy web.config SQL provider detected from configuration without project dependency");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.SQLite" connectionString="Data Source=local.sqlite;Version=3"/></connectionStrings>""");
        var sqlite=LegacyDetection();
        Check(sqlite.Provider=="SQLite"&&sqlite.SuggestedFile=="local.sqlite","Legacy web.config SQLite provider and file detected");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.OleDb" connectionString="Provider=Microsoft.ACE.OLEDB.12.0;Data Source=local.accdb"/></connectionStrings>""");
        Check(LegacyDetection().Provider=="Access","Legacy web.config Access/ACE file detected");
        Legacy("""<connectionStrings><add name="Primary" providerName="Npgsql" connectionString="Server=localhost;Database=Other;User ID=postgres"/></connectionStrings>""");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"Unsupported explicit provider never guessed as SQL Server");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Database=One"/><add name="primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Database=Two"/></connectionStrings>""");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"Duplicate XML connection names fail closed");
        Legacy("""<connectionStrings configSource="external.config"/>""");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"External configuration not executed or loaded");
        Write(legacy,"web.config","<!DOCTYPE configuration [<!ENTITY test 'test'>]><configuration/>");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"DTD rejected");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Database=Legacy"/></connectionStrings>""");
        Write(legacy,"appsettings.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=Other;Integrated Security=True\"}}");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"Conflicting XML and JSON connection key fails closed");
        File.Delete(config);
        Check(LegacyDetection().Provider=="SqlServer","SQL-specific JSON connection evidence recognized without direct package reference");
        // V324: recognition and engine readiness are deliberately distinct.
        var layered=Path.Combine(root,"five-layer-web");
        Write(layered,"src/Web/Web.csproj","""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../Domain/Domain.csproj"/><ProjectReference Include="../Services/Services.csproj"/></ItemGroup></Project>""");
        Write(layered,"src/Services/Services.csproj","""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../Data/Data.csproj"/></ItemGroup></Project>""");
        Write(layered,"src/Data/Data.csproj","""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../Shared/Shared.csproj"/></ItemGroup></Project>""");
        Write(layered,"src/Domain/Domain.csproj","""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Write(layered,"src/Shared/Shared.csproj","""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Write(layered,"unrelated/Tool.csproj","<Project />");
        var layers=GenericSourceDiscovery.Inspect(layered);
        Check(layers.Ready&&layers.Technology.Kind==WebTechnologyKind.AspNetCore&&layers.Technology.Projects.Length==5&&
            layers.Technology.Projects.Sum(x=>x.ProjectReferences.Length)==4,"Five reachable projects discovered by literal transitive references; unrelated tooling excluded");
        Write(layered,"src/Shared/Shared.csproj","""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Missing/Missing.csproj"/></ItemGroup></Project>""");
        Check(!GenericSourceDiscovery.Inspect(layered).Ready,"Missing required transitive reference blocks build readiness");
        Write(layered,"src/Shared/Shared.csproj","""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="$(ExternalProject)" Condition="'$(UseOptional)'=='true'"/></ItemGroup></Project>""");
        Check(GenericSourceDiscovery.Inspect(layered).Technology.Projects.Any(x=>x.UnresolvedReferenceCount>0),"Dynamic or conditional reference reported without MSBuild evaluation");
        var classic=Path.Combine(root,"classic-web");
        Write(classic,"Legacy.vbproj","""<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion><ProjectTypeGuids>{349c5851-65df-11da-9384-00065b846f21}</ProjectTypeGuids></PropertyGroup><ItemGroup><Reference Include="System.Web"/></ItemGroup></Project>""");
        Write(classic,"Default.aspx","<%@ Page Language=\"VB\" %>");
        Write(classic,"web.config","<configuration><system.web/></configuration>");
        var legacyWeb=GenericSourceDiscovery.Inspect(classic);
        Check(!legacyWeb.Ready&&legacyWeb.Technology.Kind==WebTechnologyKind.AspNetFramework&&legacyWeb.Technology.Frameworks.SequenceEqual(new[]{"v4.8"})&&
            legacyWeb.Technology.Projects.Single().Language=="VB.NET","Legacy ASP.NET Framework detected with exact framework and language; not marked build-ready");
        Write(classic,"Core/Core.csproj",web);
        Check(GenericSourceDiscovery.Inspect(classic).Technology.Kind==WebTechnologyKind.Ambiguous,"Mixed classic and Core startup projects require explicit selection");
        Check(GenericSourceDiscovery.Inspect(classic,Path.Combine(classic,"Core/Core.csproj")).Ready,"Existing modern C# startup remains selectable in mixed solution");
        var website=Path.Combine(root,"legacy-website-without-project");
        Write(website,"web.config","<configuration><system.web/></configuration>");
        Write(website,"Default.aspx","<%@ Page Language=\"C#\" %>");
        Check(GenericSourceDiscovery.Inspect(website) is {Ready:false,Technology.Kind:WebTechnologyKind.AspNetWebsite},"ASP.NET Web Site without csproj recognized");
        var staticSite=Path.Combine(root,"static-web");
        Write(staticSite,"home.htm","<html></html>");
        Write(staticSite,"css/site.css","");
        Write(staticSite,"js/site.js","");
        var plain=GenericSourceDiscovery.Inspect(staticSite);
        Check(!plain.Ready&&plain.Technology.Kind==WebTechnologyKind.StaticWeb&&plain.Technology.FrontendTechnologies.SequenceEqual(new[]{"HTML","CSS","JavaScript"}),"Static HTML/CSS/JS site recognized without index.html");
        var manyStatic=Path.Combine(root,"many-static-roots");
        Write(manyStatic,"one/home.html","");Write(manyStatic,"two/default.htm","");
        Check(GenericSourceDiscovery.Inspect(manyStatic).Technology.Kind==WebTechnologyKind.Ambiguous,"Multiple independent HTML roots are not guessed");
        var frontendOnly=Path.Combine(root,"frontend-only");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"vite build"},"dependencies":{"react":"18.0.0"},"devDependencies":{"vite":"6.0.0","typescript":"5.0.0"},"packageManager":"pnpm@9.0.0"}""");
        Write(frontendOnly,"pnpm-lock.yaml","");
        var react=GenericSourceDiscovery.Inspect(frontendOnly);
        Check(!react.Ready&&react.Technology.Kind==WebTechnologyKind.JavaScriptFrontend&&react.RequiresNode&&
            react.Technology.FrontendTechnologies.Contains("React")&&react.Technology.PackageManagers.SequenceEqual(new[]{"pnpm"}),"React/Vite/TypeScript and pnpm detected without execution");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"ng build"},"dependencies":{"@angular/core":"20.0.0"}}""");
        Write(frontendOnly,"angular.json","{}");File.Delete(Path.Combine(frontendOnly,"pnpm-lock.yaml"));
        Check(GenericSourceDiscovery.Inspect(frontendOnly).Technology.FrontendTechnologies.Contains("Angular"),"Angular detected");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"vite build"},"dependencies":{"vue":"3.0.0"}}""");
        Check(GenericSourceDiscovery.Inspect(frontendOnly).Technology.FrontendTechnologies.Contains("Vue"),"Vue detected");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"15.0.0","react":"19.0.0"}}""");
        Check(GenericSourceDiscovery.Inspect(frontendOnly).Technology.Kind==WebTechnologyKind.JavaScriptServer,"Next.js/SSR evidence is not treated as guaranteed static output");
        var oldCore=Path.Combine(root,"old-core");
        Write(oldCore,"Old.csproj","""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>netcoreapp3.1</TargetFramework></PropertyGroup></Project>""");
        var old=GenericSourceDiscovery.Inspect(oldCore);
        Check(!old.Ready&&old.Technology.Kind==WebTechnologyKind.AspNetCore&&old.Technology.Frameworks.Contains("netcoreapp3.1"),"Older ASP.NET Core runtime recognized without claiming support");
        var blazor=Path.Combine(root,"blazor-wasm");
        Write(blazor,"Client.csproj","""<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Check(GenericSourceDiscovery.Inspect(blazor) is {Ready:false,Technology.Kind:WebTechnologyKind.BlazorWebAssembly},"Blazor WebAssembly distinguished from server ASP.NET Core");
        var mixedPhp=Path.Combine(root,"php-mixed");
        Write(mixedPhp,"Web.csproj",web);Write(mixedPhp,"public/index.php","<?php echo 1;");
        Check(GenericSourceDiscovery.Inspect(mixedPhp) is {Ready:false,Technology.Kind:WebTechnologyKind.PhpExcluded},"PHP-based and mixed PHP input excluded before selecting .NET startup");
        var purePhp=Path.Combine(root,"php-only");Write(purePhp,"composer.json","{}");
        Check(GenericSourceDiscovery.Inspect(purePhp).Technology.Kind==WebTechnologyKind.PhpExcluded,"Composer project excluded");
        // V325: select package strategy independently of IIS readiness.
        Check(DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(staticSite)) is
            {CanPrepare:true,Strategy:TechnologyBuildStrategy.StaticCopy,RequiresNode:false},"Static browser source selects copy-only package strategy");
        Check(DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(classic,Path.Combine(classic,"Legacy.vbproj"))) is
            {CanPrepare:true,Strategy:TechnologyBuildStrategy.ClassicMsBuild},"Classic ASP.NET Framework selects Web Publishing Pipeline");
        Check(DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(website)) is
            {CanPrepare:true,Strategy:TechnologyBuildStrategy.ClassicWebSiteCompiler},"Project-less classic ASP.NET selects aspnet_compiler");
        Check(DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(oldCore)).CanPrepare==false,"Unsupported old Core runtime cannot fall into classic or static publish");
        Check(!DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(purePhp)).CanPrepare,"PHP has no package strategy");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"vite build"},"dependencies":{"react":"18.0.0"},"devDependencies":{"vite":"6.0.0"}}""");
        Check(!DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(frontendOnly)).CanPrepare,"npm browser package requires lockfile");
        Write(frontendOnly,"package-lock.json","{}");
        Check(DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(frontendOnly)) is
            {CanPrepare:true,Strategy:TechnologyBuildStrategy.NpmBrowserBuild,RequiresNode:true},"Locked npm browser source selects npm build");
        Write(frontendOnly,"deployment.manifest.json","""{"schemaVersion":1,"frontend":{"root":".","output":"dist/browser"}}""");
        Check(DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(frontendOnly)).FrontendOutput==Path.Combine("dist","browser"),"Explicit browser output selected inside frontend root");
        Write(frontendOnly,"deployment.manifest.json","""{"schemaVersion":1,"frontend":{"root":".","output":"../escape"}}""");
        Check(!DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(frontendOnly)).CanPrepare,"Browser output traversal rejected");
        Write(frontendOnly,"deployment.manifest.json","""{"schemaVersion":1,"frontend":{"root":"."}}""");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"15.0.0"}}""");
        Check(!DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(frontendOnly)).CanPrepare,"SSR cannot fall through to static packaging");
        Write(frontendOnly,"package.json","""{"scripts":{"build":"ng build"},"dependencies":{"@angular/core":"20.0.0","@angular/ssr":"20.0.0"}}""");
        Check(!DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(frontendOnly)).CanPrepare,"Angular SSR is not silently treated as a browser-only package");
        var staticPayload=Path.Combine(root,"static-payload-fixture");
        Write(staticPayload,"home.htm","<html>ok</html>");Write(staticPayload,"site.css","body{}");
        DeploymentService.ValidateTechnologyPayload(TechnologyBuildStrategy.StaticCopy,staticPayload);
        Check(true,"Non-index static root payload accepted without DLL");
        Write(staticPayload,"appsettings.json","{}");
        bool secretRejected=false;try{DeploymentService.ValidateTechnologyPayload(TechnologyBuildStrategy.StaticCopy,staticPayload);}catch(IOException){secretRejected=true;}
        Check(secretRejected,"Private application configuration rejected from static payload");
        File.Delete(Path.Combine(staticPayload,"appsettings.json"));
        Write(staticPayload,"test.php","<?php echo 1;");
        bool phpRejected=false;try{DeploymentService.ValidateTechnologyPayload(TechnologyBuildStrategy.StaticCopy,staticPayload);}catch(IOException){phpRejected=true;}
        Check(phpRejected,"Generated PHP payload rejected");
        File.Delete(Path.Combine(staticPayload,"test.php"));
        var staticPlan=DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(staticSite));
        Check(staticPlan.SupportsStandardWorkflow("Full IIS Deploy")&&staticPlan.SupportsStandardWorkflow("Fast IIS Update")&&
            staticPlan.SupportsStandardWorkflow("Fast Local Test")&&!staticPlan.SupportsStandardWorkflow("Prepared IIS Publish"),
            "Browser package has explicit standard source workflow modes only");
        var classicPlan=DeploymentService.GetTechnologyPackagePlan(GenericSourceDiscovery.Inspect(classic,Path.Combine(classic,"Legacy.vbproj")));
        Check(classicPlan.SupportsStandardWorkflow("Fast Local Test")&&classicPlan.SupportsStandardWorkflow("Full IIS Deploy")&&
            classicPlan.SupportsStandardWorkflow("Fast IIS Update")&&!classicPlan.SupportsStandardWorkflow("Prepared IIS Publish"),
            "Classic source modes enabled; prepared and foreign payload promotion remain blocked");
        Check(DeploymentService.SelectBrowserEntry(new[]{"home.htm","css/site.css"})=="home.htm"&&
            DeploymentService.SelectBrowserEntry(new[]{"other.html","index.html"})=="index.html",
            "Static default document supports non-index and conventional index entry");
        bool multipleEntriesRejected=false;
        try{DeploymentService.SelectBrowserEntry(new[]{"one.htm","two.htm"});}catch(IOException){multipleEntriesRejected=true;}
        Check(multipleEntriesRejected,"Ambiguous nonstandard root entry rejected");
        Check(IisHostingContract.For(TechnologyBuildStrategy.DotNetPublish) is {ManagedRuntimeVersion:"",ManagedPipelineMode:"Integrated",ActivationQualified:true}&&
              IisHostingContract.For(TechnologyBuildStrategy.StaticCopy) is {ManagedRuntimeVersion:"",ActivationQualified:true},
            "Modern Core and browser hosting map to No Managed Code");
        var clr=IisHostingContract.For(TechnologyBuildStrategy.ClassicMsBuild);
        Check(clr.ManagedRuntimeVersion=="v4.0"&&clr.RequiredFeatures.Contains("IIS-ASPNET45")&&clr.ActivationQualified&&!clr.Enable32Bit,
            "Classic activation contract requires CLR v4 x64 and ASP.NET IIS features");
        var xmlFixture=Path.Combine(root,"classic-binding");
        Write(xmlFixture,"web.config","""<configuration><appSettings><add key="Keep" value="Yes"/></appSettings><connectionStrings><clear/><add name="Main" providerName="System.Data.SqlClient" connectionString="Server=old;Database=old;User ID=old;Password=old;Encrypt=True"/></connectionStrings></configuration>""");
        var classicConfig=Path.Combine(xmlFixture,"web.config");
        var cp=new DeploymentProfile{DatabaseMode=DatabaseContract.SqlServer,DatabaseProvider="SqlServer",ConnectionStringName="Main",
            DatabaseName="Synthetic",SqlInstance="localhost",UseWindowsAuthentication=true};
        var original=File.ReadAllText(classicConfig);
        var bound=ClassicDatabaseConfiguration.Bind(classicConfig,cp);
        var boundXml=System.Xml.Linq.XDocument.Parse(bound);
        var cs=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder((string)boundXml.Descendants("connectionStrings").Single().Elements("add").Single().Attribute("connectionString")!);
        Check(cs.DataSource=="localhost"&&cs.InitialCatalog=="Synthetic"&&cs.IntegratedSecurity&&cs.Password==""&&
            boundXml.Descendants("appSettings").Single().Elements("add").Single().Attribute("value")?.Value=="Yes"&&
            File.ReadAllText(classicConfig)==original,"Classic XML bind preserves unrelated settings, removes embedded SQL credentials and never writes source");
        bool rejectClassic=false;
        cp.UseWindowsAuthentication=false;
        try{ClassicDatabaseConfiguration.Bind(classicConfig,cp);}catch(IOException){rejectClassic=true;}
        Check(rejectClassic,"Classic SQL auth cannot silently substitute administrative credentials");
        cp.UseWindowsAuthentication=true;
        Write(xmlFixture,"web.config","""<configuration><connectionStrings configSource="external.config"/></configuration>""");
        rejectClassic=false;try{ClassicDatabaseConfiguration.Bind(classicConfig,cp);}catch(IOException){rejectClassic=true;}
        Check(rejectClassic,"External connection configuration fails closed");
        Check(DeploymentService.ValidateClassicHealthPath("/Default.aspx")=="/Default.aspx"&&DeploymentService.ValidateClassicHealthPath("/health")=="/health","Explicit classic application health routes accepted");
        rejectClassic=false;try{DeploymentService.ValidateClassicHealthPath("/index.html");}catch(IOException){rejectClassic=true;}
        Check(rejectClassic,"Static health path is not a classic application health proof");
        IisHostingContract.ValidateNewIdentity("Synthetic Web","SyntheticPool",5089,"test.example");
        IisHostingContract.RequireUnoccupied("Synthetic Web","SyntheticPool",5089,Array.Empty<IisSiteInfo>(),Array.Empty<IisAppPoolInfo>());
        bool occupied=false;
        try{IisHostingContract.RequireUnoccupied("Synthetic Web","SyntheticPool",5089,
            new[]{new IisSiteInfo("Other","Stopped","http/*:5089:other.example",root,"OtherPool")},Array.Empty<IisAppPoolInfo>());}
        catch(IOException){occupied=true;}
        Check(occupied,"First-install dedicated port rejects even stopped host-specific existing binding");
        occupied=false;
        try{IisHostingContract.RequireUnoccupied("Synthetic Web","SyntheticPool",5089,Array.Empty<IisSiteInfo>(),new[]{new IisAppPoolInfo("SyntheticPool","Stopped")});}
        catch(IOException){occupied=true;}
        Check(occupied,"Existing same-name pool is never adopted");
        bool invalidIdentity=false;
        try{IisHostingContract.ValidateNewIdentity("Default Web Site","SyntheticPool",80,"");}catch(InvalidOperationException){invalidIdentity=true;}
        Check(invalidIdentity,"Default IIS identity protected from auto-provisioning");
        Write(staticPayload,DeploymentService.TechnologyPackageOnlyMarker,"package only");
        Check(!DeploymentService.ValidatePreparedPublish(staticPayload).Ok,"Package-only artifact cannot enter old ANCM deployment engine");
        // V344: fail-closed discovery and database settings preflight.
        var metadata=Path.Combine(root,"v344-metadata");
        Write(metadata,"Directory.Build.props","<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Write(metadata,"Web/Web.csproj","<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var selected=Path.Combine(metadata,"Web","Web.csproj");
        Check(GenericSourceDiscovery.Inspect(metadata).Ready,"Single inherited literal TFM accepted");
        Write(metadata,"Web/Web.csproj","""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup Condition="'$(Configuration)'=='Release'"><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>""");
        Check(!GenericSourceDiscovery.Inspect(metadata).Ready,"Conditional local TFM cannot fall back to parent TFM");
        Write(metadata,"Web/Web.csproj","""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net9.0</TargetFramework><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Check(!GenericSourceDiscovery.Inspect(metadata).Ready,"Conflicting local TFM declarations blocked");
        Write(metadata,"Web/Web.csproj","""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFrameworks>net10.0;net10.0-windows</TargetFrameworks></PropertyGroup></Project>""");
        Check(!GenericSourceDiscovery.Inspect(metadata).Ready,"Same-major multi-target publish requires explicit framework selection");
        Write(metadata,"Web/Web.csproj",web);
        Write(metadata,"Web/Client/package.json","""{"scripts":{"build":"next build"},"dependencies":{"next":"15.0.0"}}""");
        Write(metadata,"Web/Client/package-lock.json","{}");
        Check(!GenericSourceDiscovery.Inspect(metadata).Ready,"ASP.NET Core with associated SSR frontend is not build-ready");
        Directory.Delete(Path.Combine(metadata,"Web","Client"),true);
        Write(metadata,"appsettings.json","""{"ConnectionStrings":{"Unrelated":"Server=localhost;Database=Other;Integrated Security=true"}}""");
        Check(DatabaseContract.Detect(metadata,selected).Mode==DatabaseContract.Unknown,"Nested startup does not inherit unrelated root configuration");
        Write(metadata,"Web/appsettings.json","""{"ConnectionStrings":{"Main":"Data Source=local.db"}}""");
        Write(metadata,"Web/Web.csproj","""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../Data/Data.csproj"/></ItemGroup></Project>""");
        Write(metadata,"Data/Data.csproj","""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="10.0.0"/></ItemGroup></Project>""");
        Check(DatabaseContract.Detect(metadata,selected).Provider=="SQLite","SQLite dependency from reachable data layer detected");
        Write(metadata,"Data/Data.csproj","<Project><!-- Microsoft.EntityFrameworkCore.Sqlite --></Project>");
        Check(DatabaseContract.Detect(metadata,selected).Mode==DatabaseContract.Unknown,"Provider comment is not dependency evidence");
        Write(metadata,"Web/appsettings.json","""{"ConnectionStrings":{"Main":"Server=localhost;Database=Demo;Integrated Security=true"}}""");
        Write(metadata,"Web/appsettings.Production.json","""{"ConnectionStrings":{"Main":null}}""");
        Check(DatabaseContract.Detect(metadata,selected).Mode==DatabaseContract.Unknown,"Malformed production connection does not reuse base value");
        File.Delete(Path.Combine(metadata,"Web","appsettings.Production.json"));
        Write(metadata,"deployment.manifest.json","""{"schemaVersion":1,"database":{"provider":"SqlServer","connectionStringName":"Missing"}}""");
        Check(DatabaseContract.Detect(metadata,selected).Mode==DatabaseContract.Unknown,"Missing declared connection key is not guessed");
        File.Delete(Path.Combine(metadata,"deployment.manifest.json"));
        var contradiction=new DeploymentProfile{DatabaseMode=DatabaseContract.SqlServer,DatabaseProvider="SQLite"};
        bool rejectedProvider=false;try{DatabaseContract.ValidateMode(contradiction);}catch(InvalidDataException){rejectedProvider=true;}
        Check(rejectedProvider,"Contradictory provider/mode blocked");
        var outside=Path.Combine(root,"outside-startup.csproj");File.WriteAllText(outside,web);
        Check(DatabaseContract.Detect(metadata,outside).Mode==DatabaseContract.Unknown,"Startup outside selected root rejected");
        var sqlProfile=new DeploymentProfile{DatabaseMode=DatabaseContract.SqlServer,DatabaseProvider="SqlServer",
            DatabaseName="Synthetic",SqlInstance="localhost",ConnectionStringName="Main",UseWindowsAuthentication=true};
        var preflight=typeof(DeploymentService).GetMethod("InspectPublishedConnectionSettings",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        bool RefusedSettings()
        {
            try{preflight.Invoke(null,[Path.Combine(metadata,"Web"),sqlProfile]);return false;}
            catch(System.Reflection.TargetInvocationException ex) when(ex.InnerException is IOException){return true;}
        }
        var originalBase=File.ReadAllText(Path.Combine(metadata,"Web","appsettings.json"));
        Write(metadata,"Web/appsettings.Production.json","""{"ConnectionStrings":{"Main":null}}""");
        Check(RefusedSettings()&&File.ReadAllText(Path.Combine(metadata,"Web","appsettings.json"))==originalBase,"Published production override refused before any base rewrite");
        Write(metadata,"Web/appsettings.Production.json","""{"ConnectionStrings":{"Main":"Data Source=local.db;Mode=ReadWrite"}}""");
        Check(RefusedSettings(),"SQLite template cannot silently become SQL Server");
        Write(metadata,"Web/appsettings.Production.json","""{"connectionstrings":{"main":"Server=localhost;Database=Demo;Integrated Security=true"}}""");
        _=preflight.Invoke(null,[Path.Combine(metadata,"Web"),sqlProfile]);
        Check(File.ReadAllText(Path.Combine(metadata,"Web","appsettings.json"))==originalBase,"Case-insensitive complete settings preflight is read-only");
        // Recovery file snapshot fixture: native SQLite integrity is required.
        var recovery=Path.Combine(root,"recovery-fixture");
        Directory.CreateDirectory(recovery);
        var databaseFile=Path.Combine(recovery,"source.sqlite");
        var copyFile=Path.Combine(recovery,"copy.sqlite");
        // Actual SQLite fixture (3 pages), not a header-only invalid database.
        using(var compressed=new MemoryStream(Convert.FromBase64String("H4sIAAAAAAAC/wsO9MksSVVIyy/KTSxRMGZgYmBkZHBQUGBgYGCGYhhgAmIWJD4jA2HAzKBXVcgL0szoz8C4G0gMb5DFxC4uLs7YaFySmJSTmpyRmZMCJpidg1wdQ1wVQhydfFwVwEIamSkKnn4hru6uQQoBQZ6+jkGRCt6ukToKBYlFqXkl8UjSQa5urkGufs6uwVBJoF5NTWdGNnFJScZksFUQcQjJhGIZXAc22zRBccPI+IcBiEbBCANMjEwMkPj/zQBEo2BkAWZGZgZOAArI4UwABgAA")))
        using(var gzip=new System.IO.Compression.GZipStream(compressed,System.IO.Compression.CompressionMode.Decompress))
        using(var output=new FileStream(databaseFile,FileMode.CreateNew))
            gzip.CopyTo(output);
        RecoveryPointContract.CopyExclusiveFileDatabase(databaseFile,copyFile,"SQLite");
        Check(WorkspaceSynchronizer.Hash(databaseFile)==WorkspaceSynchronizer.Hash(copyFile),"Recovery file snapshot retains exact bytes");
        bool recoveryBlocked=false;
        try{RecoveryPointContract.CopyExclusiveFileDatabase(databaseFile,copyFile,"SQLite");}catch(IOException){recoveryBlocked=true;}
        Check(recoveryBlocked,"Recovery file copy never overwrites existing destination");
        File.WriteAllText(databaseFile+"-wal","synthetic pending WAL");
        recoveryBlocked=false;
        try{RecoveryPointContract.CopyExclusiveFileDatabase(databaseFile,Path.Combine(recovery,"second.sqlite"),"SQLite");}catch(IOException){recoveryBlocked=true;}
        Check(recoveryBlocked&&File.Exists(databaseFile+"-wal"),"Pending SQLite WAL blocks copy without deleting sidecar");
        File.Delete(databaseFile+"-wal");
        using(var held=new FileStream(databaseFile,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite))
        {
            recoveryBlocked=false;
            try{RecoveryPointContract.CopyExclusiveFileDatabase(databaseFile,Path.Combine(recovery,"locked.sqlite"),"SQLite");}catch(IOException){recoveryBlocked=true;}
            Check(recoveryBlocked,"Open writer blocks exclusive physical database snapshot");
        }
        var accessFile=Path.Combine(recovery,"source.accdb");
        File.WriteAllText(accessFile,"synthetic access fixture");
        File.WriteAllText(Path.ChangeExtension(accessFile,".laccdb"),"locked");
        recoveryBlocked=false;
        try{RecoveryPointContract.CopyExclusiveFileDatabase(accessFile,Path.Combine(recovery,"copy.accdb"),"Access");}catch(IOException){recoveryBlocked=true;}
        Check(recoveryBlocked,"Access lock sidecar blocks physical backup");
        var recoveryProfile=new DeploymentProfile {DatabaseMode=DatabaseContract.None,DatabaseProvider="",ConnectionStringName="",
            DatabaseName="",SqlInstance="",DatabaseFilePath=""};
        var binding=RecoveryPointContract.DatabaseBinding(recoveryProfile);
        Check(binding.Length==64,"No-database recovery point has deterministic nonsecret selection binding");
        recoveryProfile.SqlPassword="synthetic-secret";
        Check(RecoveryPointContract.DatabaseBinding(recoveryProfile)==binding,"Recovery receipt selection hash never uses SQL credentials");
        recoveryProfile.DatabaseMode=DatabaseContract.SqlServer;recoveryProfile.DatabaseProvider="SqlServer";
        recoveryProfile.ConnectionStringName="Main";recoveryProfile.SqlInstance="localhost";recoveryProfile.DatabaseName="Fixture";
        Check(RecoveryPointContract.DatabaseBinding(recoveryProfile)!=binding,"Recovery point rejects changed database selection");
        Console.WriteLine("Generic source discovery, technology package and recovery file tests complete; no actual build, IIS, SQL or scripts executed.");
    }
}
