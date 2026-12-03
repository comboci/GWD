'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const d=app('Services/DeploymentService.cs');
const publish=section(d,'public async Task<string> PublishAsync','private static bool IsStaleStaticWebAssetFailure');
const local=section(d,'private async Task BuildFastLocalTestAsync','private static (bool Ok, string Detail) CheckFrontendDependenciesFast');
const args=section(d,'private static string BuildSourceRestoreArguments','private static void WriteNugetConfigIfChanged');
const config=section(d,'private static void WriteNugetConfigIfChanged','private static string WriteNugetConfig(');
const core=section(d,'private async Task<OfflinePackageValidation> ValidateOfflinePackageCoreAsync','private static IReadOnlyList<string> DetectBuildCommandBinaries');
const smoke=read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs');
const sql=app('PortfolioDeployment/NSPPortfolio.Sql.ps1'),install=app('PortfolioDeployment/Install-NSPPortfolioIis.ps1'),common=app('PortfolioDeployment/NSPPortfolio.Common.ps1');
const ci=read('.github/workflows/portfolio-http.yml');
const checks=[
 ['restore graph aligned with build configuration',args.includes('profile.BuildMode == "Fast Local Test" ? profile.LocalBuildConfiguration : "Release"')&&args.includes('-p:Configuration={configuration} -p:SkipClientBuild=true')&&publish.includes('-c Release -o')&&local.includes('-c {profile.LocalBuildConfiguration} --no-restore')],
 ['offline config required and network policy retained',args.includes('offlineOnly && string.IsNullOrWhiteSpace(config)')&&args.includes('if (offlineOnly) args += " --no-http-cache"')&&core.includes('BuildSourceRestoreArguments(profile, paths.NugetPackages, paths.Config, offlineOnly: true)')],
 ['hybrid and online source deployment share explicit restore arguments',publish.includes('BuildSourceRestoreArguments(profile, fastCache.NugetPackages, localFirstConfig, offlineOnly: false)')&&publish.includes('WriteNugetConfig(profile, offlineOnly: false)')],
 ['unchanged config does not write or touch timestamp',ordered(config,'File.Exists(path)','File.ReadAllBytes(path).AsSpan().SequenceEqual(content)','return;','FileMode.CreateNew')&&d.includes('WriteNugetConfigIfChanged(configPath, lines)')],
 ['atomic changed config writes and cleanup',ordered(config,'DeploymentPathSafety.Normalize(path)','FileMode.CreateNew','stream.Flush(flushToDisk: true)','File.Move(temp, path, overwrite: true)','finally','File.Delete(temp)')],
 ['current invocation tracks actual successful restore',ordered(local,'var restoredThisInvocation = false;','if (!validation.Ok) throw','restoredThisInvocation = true;','Always invoke MSBuild.','if (!restoredThisInvocation)','_runner.RunCheckedAsync(dotnet, args','restoredThisInvocation = true;','-c {profile.LocalBuildConfiguration} --no-restore')],
 ['local restore respects selected dependency policy',local.includes('var offlineOnly = IsOfflineOnly(profile)')&&local.includes('WriteNugetConfig(profile, offlineOnly: true)')&&local.includes('NormalizeDependencyMode(profile.DependencyResolutionMode) == "Hybrid"')&&local.includes('BuildSourceRestoreArguments(profile, paths.NugetPackages, config, offlineOnly)')],
 ['offline and prepared full publish behavior retained',publish.includes('Offline Package Validation already completed dependency restore')&&publish.includes('Visual Studio prepared mode: dotnet restore is skipped')&&publish.includes('Prepared Publish is already published.')],
 ['Portfolio SQL PowerShell adapter fixed without relaxing encryption',sql.includes("$builder['Data Source']=$Instance")&&sql.includes('$builder.psbase.ConnectionString')&&sql.includes("$builder['Encrypt']=$true;$builder['TrustServerCertificate']=$false")&&install.includes("$cs['Data Source']=$SqlInstance")&&install.includes("$cs.psbase.ConnectionString")&&common.includes("$conn['Initial Catalog'] -ne 'NSPPortfolio'")],
 ['workspace tests added to CI with real version name',ci.includes('--workspace-sync')&&ci.includes('verify-v307-restore-build.cjs')&&ci.includes('GWD-V${{ steps.release.outputs.version }}-Windows-x64')],
 ['new isolated fixtures authored',smoke.includes('Identical NuGet configuration preserves timestamp')&&smoke.includes('Offline restore refuses missing explicit local-only config')&&smoke.includes('Changed NuGet configuration is replaced')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
