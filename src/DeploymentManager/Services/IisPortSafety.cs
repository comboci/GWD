using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

/// <summary>Read-only port inventory; a reservation alone is not a conflict.</summary>
public sealed class IisPortSafety(CommandRunner runner)
{
    public sealed record Result(bool BlocksDeployment,bool Conflict,bool Potential,string Detail)
    {
        internal bool ReservationOnly { get; init; }
    }
    public sealed record Binding(string Site,string State,string Protocol,string Ip,int Port,string Host);
    private static readonly ConditionalWeakTable<CommandRunner, UrlReservationInventory> Reservations = new();

    public static Binding[] ParseBindings(IEnumerable<IisSiteInfo> sites) =>
        ParseBindingRows(sites.Select(site => (site.Name, site.State, site.Bindings)));

    internal static Binding[] ParseBindingRows(IEnumerable<(string Name, string State, string Bindings)> sites)
    {
        var result=new List<Binding>();
        foreach(var site in sites)
        {
            if(string.IsNullOrWhiteSpace(site.Bindings))continue;
            foreach(var value in site.Bindings.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                var binding = ParseBinding(site.Name, site.State, value);
                if (binding is not null) result.Add(binding);
            }
        }
        return result.ToArray();
    }

    internal static Binding? ParseBinding(string site, string state, string value)
    {
        if (!value.StartsWith("http/", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https/", StringComparison.OrdinalIgnoreCase)) return null;
        var match = Regex.Match(value, @"\A(?<protocol>[^/]+)/(?<ip>\[[^\]]+\]|[^:]*):(?<port>[0-9]+):(?<host>.*)\z");
        if (!match.Success) throw new FormatException("Incomplete HTTP binding: " + site);
        if (!int.TryParse(match.Groups["port"].Value, out var port) || port is < 1 or > 65535)
            throw new FormatException("Invalid binding port.");
        return new(site, state, match.Groups["protocol"].Value.ToLowerInvariant(), match.Groups["ip"].Value, port, match.Groups["host"].Value);
    }
    public static Result Evaluate(int port,string site,string host,IEnumerable<Binding> bindings,bool tcpListening,bool urlReserved,string ip = "*")
    {
        var selected=bindings.Where(x=>x.Port==port).ToArray();
        bool Overlaps(string other) => ip == "*" || other == "*" || other.Equals(ip,StringComparison.OrdinalIgnoreCase);
        var conflicts=selected.Where(x=>Overlaps(x.Ip)&&!x.Site.Equals(site,StringComparison.OrdinalIgnoreCase)&&
            (x.Protocol=="https"||x.Host.Equals(host,StringComparison.OrdinalIgnoreCase))).ToArray();
        if(conflicts.Length>0)return new(true,true,false,$"Port {port} conflicts with "+string.Join("; ",conflicts.Select(x=>$"{x.Site} ({x.Protocol} {x.Ip}:{x.Port}:{x.Host})")));
        var own=selected.Any(x=>Overlaps(x.Ip)&&x.Protocol=="http"&&x.Site.Equals(site,StringComparison.OrdinalIgnoreCase)&&x.Host.Equals(host,StringComparison.OrdinalIgnoreCase));
        var activeKnown=selected.Any(x=>x.Protocol=="http"&&x.State=="Started");
        if(tcpListening&&!activeKnown)return new(true,true,false,$"Port {port} has an active TCP listener not explained by a running IIS HTTP binding. Verify the process/service owner.");
        var warnings=new List<string>();
        if(selected.Any(x=>!x.Site.Equals(site,StringComparison.OrdinalIgnoreCase)))warnings.Add("other host-specific bindings share this port; inspect IP/host routing");
        if(urlReserved)warnings.Add("HTTP.sys URL reservation present (not proof of a conflict)");
        if(tcpListening&&activeKnown&&!own)warnings.Add("TCP listener is consistent with IIS but exact service ownership has not been proven");
        return new(false,false,warnings.Count>0,$"HTTP port {port}: "+(own?"selected site's existing binding":"no definite conflicting binding")+(warnings.Count>0?"; "+string.Join("; ",warnings):"."))
        { ReservationOnly = urlReserved && warnings.Count == 1 && !tcpListening && selected.Length == 0 };
    }
    public async Task<Result> InspectAsync(DeploymentProfile profile,CancellationToken ct=default,
        bool allowCachedReservations=false)
    {
        if(profile.TargetMode!="Local Server")return new(true,false,true,"Remote port ownership is not verified by local inventory.");
        var appcmd=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","inetsrv","appcmd.exe");
        if(!File.Exists(appcmd))return new(true,false,true,"IIS management tools not installed; port ownership unknown.");
        var result=await runner.RunIisInventoryAsync(appcmd,"list site /xml",ct,TimeSpan.FromSeconds(15));
        if(result.ExitCode!=0||!string.IsNullOrWhiteSpace(result.Error)||result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
            throw new IOException("Read-only inventory failed: list site /xml");
        return await InspectBindingsAsync(profile,IisInventoryParser.ParseSiteBindings(result.Output),ct,allowCachedReservations);
    }

    // Only an already-read, complete current site inventory may be supplied by
    // the initial-target planner. TCP listeners are always observed anew.
    internal async Task<Result> InspectBindingsAsync(DeploymentProfile profile,Binding[] bindings,CancellationToken ct,
        bool allowCachedReservations=false)
    {
        ct.ThrowIfCancellationRequested();
        if(profile.TargetMode!="Local Server")return new(true,false,true,"Remote port ownership is not verified by local inventory.");
        var hasReservation = await ReadReservationForPortAsync(profile, ct, allowCachedReservations);
        return await InspectObservedBindingsAsync(profile, bindings, hasReservation, ct);
    }

    // Only ordinary existing-target preflight uses this operation-local
    // observation. Obtain advisory reservations first so a slow netsh read
    // cannot age the fresh site inventory. No state is retained across calls.
    internal async Task<IisSafety.ExclusiveObservation> ObserveExistingTargetAsync(
        IisSafety iis, DeploymentProfile profile, CancellationToken ct, bool allowCachedReservations = false)
    {
        ct.ThrowIfCancellationRequested();
        if (profile.TargetMode != "Local Server")
            throw new IOException("Remote port ownership is not verified by local inventory.");
        var hasReservation = await ReadReservationForPortAsync(profile, ct, allowCachedReservations);
        var observed = await iis.ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct,
            expectedSiteId: null, requiredState: null, inspectSiteInventory: async (xml, token) =>
            {
                var decision = await InspectObservedBindingsAsync(profile,
                    IisInventoryParser.ParseSiteBindings(xml), hasReservation, token);
                if (decision.BlocksDeployment) throw new IOException(decision.Detail);
            });
        runner.Report("[IIS][PERF] Existing-target preflight: shared fresh site inventory for port and identity; site_xml_reads_avoided=1");
        return observed;
    }

    private async Task<bool> ReadReservationForPortAsync(DeploymentProfile profile, CancellationToken ct,
        bool allowCachedReservations)
    {
        ct.ThrowIfCancellationRequested();
        var reservation=await Reservations.GetValue(runner,_=>new UrlReservationInventory())
            .ReadAsync(runner.RunUrlAclInventoryAsync,allowCachedReservations,ct);
        runner.Report(reservation.Reused
            ? "[IIS][URLACL] Recent complete reservation inventory reused for preliminary check."
            : "[IIS][URLACL] Fresh complete reservation inventory checked.");
        return Regex.IsMatch(reservation.Output,$@"https?://[^\s/]+:{profile.HttpPort}/",RegexOptions.IgnoreCase);
    }

    private async Task<Result> InspectObservedBindingsAsync(DeploymentProfile profile, Binding[] bindings,
        bool hasReservation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ip=IisEndpoint.BindingIp(profile);
        var listening=IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x=>x.Port==profile.HttpPort &&
            (ip=="*" || x.Address.Equals(IPAddress.Any) || x.Address.Equals(IPAddress.IPv6Any) || x.Address.Equals(IPAddress.Parse(ip.Trim('[',']')))));
        var decision=Evaluate(profile.HttpPort,profile.SiteName,profile.HostHeader,bindings,listening,hasReservation,ip);
        if(decision.Conflict&&listening)
        {
            // netstat ownership is supplementary; failure never converts a
            // confirmed conflict into an available port.
            try
            {
                var result=await runner.RunAsync("netstat.exe","-ano -p tcp",ct:ct,timeout:TimeSpan.FromSeconds(15));
                if(result.ExitCode!=0||!string.IsNullOrWhiteSpace(result.Error)||result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
                    throw new IOException("Read-only inventory failed: netstat");
                var pids=result.Output.Split('\n').Select(l=>Regex.Match(l,$@"^\s*TCP\s+\S+:{profile.HttpPort}\s+\S+:0\s+LISTENING\s+(\d+)\s*$",RegexOptions.IgnoreCase))
                    .Where(m=>m.Success).Select(m=>m.Groups[1].Value).Distinct().ToArray();
                if(pids.Length>0)decision=decision with{Detail=decision.Detail+" Listener PID(s): "+string.Join(", ",pids)};
            }
            catch(Exception ex)when(ex is IOException or TimeoutException or System.ComponentModel.Win32Exception){ }
        }
        return decision;
    }
}
