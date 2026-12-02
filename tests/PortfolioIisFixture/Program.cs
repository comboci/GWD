using System.Text.Json;

// Synthetic fixture only, NOT Portfolio Builder or SQL acceptance.
// Exercise the same IIS/HTTP release identity and rollback contract.
var app=WebApplication.CreateBuilder(args).Build();
var root=AppContext.BaseDirectory;
using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"nsp-portfolio-release.json")));
var commit=doc.RootElement.GetProperty("commit").GetString();
var releaseId=doc.RootElement.GetProperty("releaseId").GetString();
bool fail=File.Exists(Path.Combine(root,"fixture-fail-health"));
app.MapGet("/",()=>Results.Text("GWD IIS test fixture"));
app.MapGet("/api/health",()=>fail?Results.StatusCode(503):Results.Json(new{
    status="ready",service="NSP.Portfolio.Server",schema=3,browserVersion=348,protocol="http",
    version="0.4.3",commit,releaseId
}));
app.Run();
