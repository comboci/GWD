[CmdletBinding()]
param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference='Stop'
. "$PSScriptRoot\..\src\DeploymentManager\PortfolioDeployment\NSPPortfolio.Common.ps1"
$base=Join-Path $Root 'fixture-base'
dotnet publish "$PSScriptRoot\PortfolioIisFixture\PortfolioIisFixture.csproj" -c Release -o $base
if($LASTEXITCODE -ne 0){throw 'Fixture publish failed.'}
$editor=Join-Path $base 'EditorSource'
New-Item -ItemType Directory -Path (Join-Path $editor 'Portfolio Instruction') -Force | Out-Null
Set-Content -LiteralPath (Join-Path $editor 'index.html') -Value '<!doctype html><title>Fixture only</title>'
foreach($file in @('feature.js','feature.json','SECTIONS_STRUCTURE.json')){
    Set-Content -LiteralPath (Join-Path (Join-Path $editor 'Portfolio Instruction') $file) -Value '{}'
}
foreach($entry in @(@{name='A';digit='a'},@{name='B';digit='b'},@{name='BAD';digit='c'})){
    $dest=Join-Path $Root ('fixture-'+$entry.name)
    Copy-Item -LiteralPath $base -Destination $dest -Recurse
    if($entry.name -eq 'BAD'){Set-Content -LiteralPath (Join-Path $dest 'fixture-fail-health') -Value 'test'}
    $commit=$entry.digit*40
    $manifest=[ordered]@{contract=2;protocol='http';serverVersion='0.4.3';sqlSchema=3;browserVersion=348;
        commit=$commit;releaseId='0.4.3-'+$commit.Substring(0,12);files=@(Get-NspInventory $dest 'nsp-portfolio-release.json')}
    $manifest|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $dest 'nsp-portfolio-release.json') -Encoding UTF8
    [void](Read-NspRelease $dest)
    ('GWD_PORTFOLIO_FIXTURE_'+$entry.name+'='+$dest) | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
}
