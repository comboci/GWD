'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const w=app('WizardForm.cs'),src=app('WizardForm.SourceAndTarget.cs'),pr=app('WizardForm.Projects.cs');
const engine=app('Services/DeploymentService.cs'),model=app('Models/DeploymentProfile.cs');
const p=read('src/DeploymentManager.SmokeTests/V311ProfileCatalogTests.cs'),db=read('src/DeploymentManager.SmokeTests/V310WorkflowTests.cs');
const workflow=read('.github/workflows/portfolio-http.yml');
const location=section(w,'private static string NormalizeAutoHostingRoot','private static string SafeApplicationFolderName');
const connections=section(engine,'private static List<ConnectionSettingsPlan> InspectPublishedConnectionSettings','public void WriteConnectionString');
const checks=[
 ['blank hosting path derives from application name',location.includes('SafeApplicationFolderName(applicationName)')&&location.includes('SafeApplicationFolderName(newApplicationName)')],
 ['existing paths preserved',location.split('return hostingRoot;').length===3&&!location.includes('Path.GetFileName')&&!location.includes('NSPOfficeAutomation')],
 ['generic source identity suggestions only for blank fields',src.includes('app.Text == expected.App && string.IsNullOrWhiteSpace(app.Text)')&&src.includes('site.Text == expected.Site && string.IsNullOrWhiteSpace(site.Text)')&&src.includes('pool.Text == expected.Pool && string.IsNullOrWhiteSpace(pool.Text)')],
 ['new backup root generic; backup OFF',pr.includes('BackupRoot = @"C:\\WebDeploymentBackups"')&&model.includes('CreateBackupBeforeDeployment { get; set; } = false')],
 ['no invented connection section or product alias',connections.includes('if(sections.Length==0)continue;')&&!connections.includes('new JsonObject()')&&!connections.includes('"DefaultConnection"')&&!connections.includes('"NSPOffice"')],
 ['only declared case-insensitive key or explicit selection',connections.includes('strings.Select(x=>x.Key).Where(x=>x.Equals(profile.ConnectionStringName,StringComparison.OrdinalIgnoreCase))')&&connections.includes('if(!named&&plans.SelectMany(p=>p.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=1)')],
 ['missing keys and provider conversion fail before writes',connections.includes('if(plans.Count==0)')&&connections.includes('no key was fabricated')&&connections.includes('DatabaseContract.RequireSqlConnectionTemplate(value)')&&connections.includes('DatabaseContract.RewriteLocalConnection(value,profile)')],
 ['No Database bypasses published configuration',connections.includes('if(profile.DatabaseMode==DatabaseContract.None)return plans;')],
 ['Windows fixtures for path and key preservation',p.includes('Stored hosting path is not normalized into another target')&&db.includes('ambiguous published settings remain byte-for-byte unchanged')&&db.includes('explicit connection selection leaves unrelated override untouched')&&db.includes('missing connection sections are not created')],
 ['manual Windows workflow runs V346 and V347 guards',workflow.includes('workflow_dispatch:')&&workflow.includes('verify-v346-minimal-build.cjs')&&workflow.includes('verify-v347-generic-profile.cjs')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows compilation and runtime acceptance are separate.');
