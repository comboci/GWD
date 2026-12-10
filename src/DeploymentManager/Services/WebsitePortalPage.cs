namespace GenericWeb.DeploymentManager.Services;

// No server-side application, external scripts, fonts, CDN or database.
internal static class WebsitePortalPage
{
    internal const string Config = """
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <system.webServer>
    <defaultDocument enabled="true">
      <files><clear/><add value="index.html"/></files>
    </defaultDocument>
    <directoryBrowse enabled="false"/>
    <staticContent>
      <remove fileExtension=".json"/>
      <mimeMap fileExtension=".json" mimeType="application/json"/>
      <clientCache cacheControlMode="DisableCache"/>
    </staticContent>
    <httpProtocol>
      <customHeaders>
        <remove name="X-Content-Type-Options"/>
        <add name="X-Content-Type-Options" value="nosniff"/>
        <remove name="Referrer-Policy"/>
        <add name="Referrer-Policy" value="no-referrer"/>
      </customHeaders>
    </httpProtocol>
  </system.webServer>
</configuration>
""";

    internal const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'self'; img-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'">
<title>NSP Website Portal</title>
<style>
:root{color-scheme:light;--ink:#172b42;--muted:#60748a;--blue:#184d83;--line:#dce5ed}
*{box-sizing:border-box}body{margin:0;background:#f2f5f8;color:var(--ink);font:16px/1.5 system-ui,Segoe UI,sans-serif}
main{max-width:980px;margin:auto;padding:40px 22px 24px}header{display:flex;align-items:center;gap:18px;margin-bottom:26px}
.brand{font-size:30px;font-weight:800;letter-spacing:.07em;color:var(--blue)}#logo{max-width:180px;max-height:70px;object-fit:contain}
h1{font-size:clamp(24px,4vw,36px);line-height:1.15;margin:0}p{margin:6px 0;color:var(--muted)}
#notice{background:#fff;border:1px solid var(--line);border-radius:10px;padding:13px 15px;margin-bottom:20px;font-size:14px}
#sites{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,290px),1fr));gap:16px}
article{background:white;border:1px solid var(--line);border-radius:13px;padding:20px;box-shadow:0 2px 6px #172b4208}
article h2{font-size:19px;margin:0 0 7px;overflow-wrap:anywhere}.state{display:inline-block;font-size:13px;font-weight:600;margin-bottom:14px}
.started{color:#246b47}.stopped{color:#a44338}.unknown{color:#90611c}
a{display:block;color:var(--blue);text-decoration:none;font-weight:650;border:1px solid var(--line);padding:10px 12px;border-radius:8px;margin-top:8px;overflow-wrap:anywhere}
a:hover,a:focus-visible{outline:2px solid #3475b8;background:#edf5fd}small{display:block;color:var(--muted);font-size:12px}
footer{margin-top:24px;color:var(--muted);font-size:13px} [hidden]{display:none!important}
</style>
</head>
<body><main id="gwd-portal">
<header><span id="wordmark" class="brand">NSP</span><img id="logo" alt="NSP logo" hidden>
<div><h1>Website Portal</h1><p>Applications configured on this server</p></div></header>
<div id="notice" role="status">Reading website catalog…</div>
<section id="sites" aria-label="Available websites"></section>
<footer>IIS state is not an application health check. Catalog refreshes while GWD is running.</footer>
</main><script>
"use strict";
const notice=document.getElementById("notice"), sites=document.getElementById("sites");
const logo=document.getElementById("logo"), wordmark=document.getElementById("wordmark");
let pending=false, last=null, lastKey="", logoKey="";
function linkFor(b){
  if(!b||!["http","https"].includes(b.scheme)||!Number.isInteger(b.port)||b.port<1||b.port>65535)return null;
  let host=b.host||b.ip||location.hostname;
  if(typeof host!=="string"||!host||/[\s\/\\@?#]/.test(host))return null;
  if(host.includes(":")&&!host.startsWith("["))host="["+host+"]";
  try{
    const url=new URL(b.scheme+"://"+host+":"+b.port+"/");
    return url.protocol===b.scheme+":" && !url.username&&!url.password?url:null;
  }catch{return null;}
}
function render(data){
  const key=JSON.stringify(data.sites);
  if(key!==lastKey){
    const cards=document.createDocumentFragment();
    for(const s of data.sites){
      const card=document.createElement("article"), name=document.createElement("h2"), status=document.createElement("span");
      name.textContent=s.name;card.append(name);
      const state=["Started","Stopped"].includes(s.state)?s.state:"Unknown";
      status.className="state "+state.toLowerCase();status.textContent="IIS: "+state;card.append(status);
      let count=0;
      for(const binding of Array.isArray(s.bindings)?s.bindings:[]){
        const url=linkFor(binding);if(!url)continue;
        count++;const a=document.createElement("a"), detail=document.createElement("small");
        a.href=url.href;a.textContent="Open website · "+binding.scheme.toUpperCase()+" "+binding.port;
        detail.textContent=url.origin;a.append(detail);card.append(a);
      }
      if(!count){const p=document.createElement("p");p.textContent="No supported HTTP(S) endpoint.";card.append(p);}
      cards.append(card);
    }
    if(!data.sites.length){const p=document.createElement("p");p.textContent="No other IIS websites are configured.";cards.append(p);}
    sites.replaceChildren(cards);lastKey=key;
  }
  if(data.logo&&logoKey!==(data.logoVersion||"present")){
    logoKey=data.logoVersion||"present";logo.src="logo.png?v="+encodeURIComponent(logoKey);
  }
  if(!data.logo){logoKey="";logo.removeAttribute("src");logo.hidden=true;wordmark.hidden=false;}
  last=data;
  showAge();
}
logo.onload=()=>{if(!logoKey)return;logo.hidden=false;wordmark.hidden=true;};
// A transient image failure must not mark this version as already loaded.
logo.onerror=()=>{logoKey="";logo.hidden=true;wordmark.hidden=false;};
function showAge(error=false){
  if(!last){notice.textContent="Website catalog unavailable. Ask the server administrator to start GWD and refresh the portal.";return;}
  const at=new Date(last.observedUtc),age=Date.now()-at.getTime();
  const stale=!Number.isFinite(age)||age>45000||age< -30000||error;
  notice.textContent=(stale?"Last known inventory — not live. ":"IIS inventory — ")+"Observed: "+at.toLocaleString();
}
async function load(){
  if(pending)return;pending=true;
  const controller=new AbortController(),timeout=setTimeout(()=>controller.abort(),4500);
  try{
    const response=await fetch("websites.json",{cache:"no-store",signal:controller.signal});
    if(!response.ok)throw Error("catalog unavailable");
    const data=await response.json();
    if(data.schema!==1||!Array.isArray(data.sites))throw Error("invalid catalog");
    render(data);
  }catch{showAge(true);}finally{clearTimeout(timeout);pending=false;}
}
load();setInterval(load,5000);
</script></body></html>
""";
}
