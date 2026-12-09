'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const d=app('Services/DeploymentService.cs'), v345=app('Services/DeploymentService.V345.cs');
const publish=section(d,'public async Task<string> PublishAsync','private static bool IsStaleStaticWebAssetFailure');
const local=section(d,'private async Task BuildFastLocalTestAsync','private static (bool Ok, string Detail) CheckFrontendDependenciesFast');
const eligibility=section(d,'private static bool CanCombineOfflineFrontendInstall','private async Task<OfflinePackageValidation> InstallLockedOfflineFrontendForBuildAsync');
const combined=section(d,'private async Task<OfflinePackageValidation> InstallLockedOfflineFrontendForBuildAsync','private async Task<OfflinePackageValidation> ValidateOfflinePackageCoreAsync');
const core=section(d,'private async Task<OfflinePackageValidation> ValidateOfflinePackageCoreAsync','private static IReadOnlyList<string> DetectBuildCommandBinaries');
const manual=section(d,'public async Task<OfflinePackageValidation> ValidateOfflinePackageAsync','private Task<OfflinePackageValidation> ValidateOfflinePackageForBuildAsync');
const smoke=read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs');
const checks=[
 ['only build path opts into combined install',publish.includes('ValidateOfflinePackageForBuildAsync(profile, ct)')&&local.includes('ValidateOfflinePackageForBuildAsync(profile, ct)')&&manual.includes('ValidateOfflinePackageCoreAsync(profile, ct)')&&!manual.includes('installForBuild: true')&&core.includes('bool installForBuild = false')],
 ['no existing node_modules replacement in combined path',ordered(eligibility,'DeploymentPathSafety.Normalize(client)','File.GetAttributes(modules); return false;','catch (FileNotFoundException)')&&eligibility.includes('FileAttributes.ReparsePoint')],
 ['real lockfiles required',eligibility.includes('RegularFile(Path.Combine(client, "package.json"))')&&eligibility.includes('"npm-shrinkwrap.json", "package-lock.json"')&&eligibility.includes('return lockPresent;')],
 ['NuGet restore retained before combined choice',ordered(core,'var restore = await _runner.RunAsync(dotnet','if (restore.ExitCode != 0)','if (installForBuild','InstallLockedOfflineFrontendForBuildAsync')],
 ['actual locked offline npm command; scripts enabled',ordered(combined,'CanCombineOfflineFrontendInstall(client)','BuildNpmInstallArguments("Offline Only", cache, "ci", ignoreScripts: false)','_runner.RunAsync(npm, args, client, ct')&&d.includes('"{command} --offline --cache')],
 ['unqualified projects keep clean isolated validation',core.includes('profile.BuildMode is ("Full IIS Deploy" or "Fast Local Test")')&&core.includes('ValidateNpmOfflineCacheFromCleanInstallAsync(npm, client, paths.NpmCache, ct)')&&combined.includes('ValidateNpmOfflineCacheFromCleanInstallAsync(npm, client, cache, ct)')],
 ['full publish still checks actual installed tree and tools',publish.includes('EnsureLockedFrontendDependenciesAsync(profile, clientFolder, npm')&&v345.includes('InstalledNpmPackagesPresent(client, packages)')&&v345.includes('InstalledNpmPackagesPresent(client, present)')&&v345.includes('CheckFrontendDependenciesFast(client)')&&v345.includes('RepairFrontendDependenciesAsync(npm, client, profile, ct)')],
 ['local install evidence scoped to current invocation',local.includes('var frontendInstalledDuringValidation = false;')&&ordered(local,'frontendInstalledDuringValidation = validation.FrontendInstalledForBuild','EnsureLockedFrontendDependenciesAsync','frontendWorkRequired |= installed','Frontend incremental build')&&v345.includes('if (installedThisInvocation)')],
 ['failure and cancellation do not promote combined success',ordered(combined,'if (install.ExitCode != 0)','return new(false,','RepairBrokenEsbuildAndRetryAsync','ct.ThrowIfCancellationRequested();','FrontendInstalledForBuild = true')&&d.includes('catch (Exception retryEx) when (retryEx is not OperationCanceledException)')],
 ['manual cache test remains isolated and script-free',d.includes('npm-offline-test')&&d.includes('BuildNpmInstallArguments("Offline Only", cache, command, ignoreScripts: true)')],
 ['runtime eligibility fixtures authored',smoke.includes('Existing node_modules remains intact')&&smoke.includes('Unsafe alternate lockfile cannot qualify')&&smoke.includes('npm shrinkwrap is accepted')],
 ['version consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
