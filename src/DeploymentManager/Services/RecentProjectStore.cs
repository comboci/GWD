using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

internal sealed record RecentProject(string Name, string Path, DateTime LastUseUtc, bool Valid, string Detail, string FileHash, DeploymentProfile? Profile, bool SourceLocked);

// One profile catalog for GUI and CLI. Legacy Projects and usage metadata
// are migration inputs, never a second selectable store.
internal sealed class RecentProjectStore(AppDataService data)
{
    internal string ProfilesFolder => data.Profiles;
    internal string ArchiveFolder => Path.Combine(data.Root,"ProfileArchive");
    internal string LegacyFolder => data.LegacyProjects;
    private string UsesFolder => Path.Combine(data.Root,"ProfileUsage");
    private static string Digest(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private string UsePath(string path)=>Path.Combine(UsesFolder,Digest(Path.GetFullPath(path).ToUpperInvariant())+".json");

    internal static string? Identity(DeploymentProfile profile)
    {
        if(string.IsNullOrWhiteSpace(profile.ApplicationName)||string.IsNullOrWhiteSpace(profile.SiteName)||string.IsNullOrWhiteSpace(profile.TargetHost))return null;
        string Norm(string value)=>value.Trim().ToUpperInvariant();
        var host=Norm(profile.TargetHost);
        if(profile.TargetMode=="Local Server" && (host is "." or "LOCALHOST" or "(LOCAL)" or "127.0.0.1" or "::1" ||host==Norm(Environment.MachineName)))host=Norm(Environment.MachineName);
        return JsonSerializer.Serialize(new[]{Norm(profile.ApplicationName),Norm(profile.SiteName),Norm(profile.TargetMode),host});
    }
    private static bool SameSettings(RecentProject a,RecentProject b)=>a.Profile is not null&&b.Profile is not null&&a.SourceLocked==b.SourceLocked&&
        JsonSerializer.Serialize(a.Profile)==JsonSerializer.Serialize(b.Profile);
    private static bool SamePath(string a,string b)=>string.Equals(Path.GetFullPath(a),Path.GetFullPath(b),StringComparison.OrdinalIgnoreCase);
    private T Locked<T>(Func<T> action, bool ensureProfilesFolder = true)
    {
        using var lease=new Mutex(false,@"Global\NSP.GWD.ProjectProfileWriter.V1");
        bool acquired=false;
        try
        {
            try{acquired=lease.WaitOne(TimeSpan.FromSeconds(5));}catch(AbandonedMutexException){acquired=true;}
            if(!acquired)throw new IOException("Another profile writer is active.");
            if (ensureProfilesFolder) Directory.CreateDirectory(DeploymentPathSafety.Normalize(ProfilesFolder));
            return action();
        }
        finally{if(acquired)lease.ReleaseMutex();}
    }
    private string RequireManagedPath(string path)
    {
        var full=DeploymentPathSafety.Normalize(path);
        if(!SamePath(Path.GetDirectoryName(full)!,ProfilesFolder)||!Path.GetExtension(full).Equals(".json",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a JSON profile inside the managed Profiles directory. Use Export Profile Copy for an external file.");
        return full;
    }
    private RecentProject ReadEntry(string path)
    {
        var name=Path.GetFileNameWithoutExtension(path);
        string hash="";DateTime time=DateTime.MinValue;
        try
        {
            DeploymentPathSafety.Normalize(path);
            time=File.GetLastWriteTimeUtc(path);
            var use=UsePath(path);
            if(File.Exists(use))time=File.GetLastWriteTimeUtc(use);
            hash=WorkspaceSynchronizer.Hash(path);
            var loaded=WizardForm.ReadProjectProfileFile(path);
            if(hash!=WorkspaceSynchronizer.Hash(path))throw new IOException("Profile changed while reading.");
            if(string.IsNullOrWhiteSpace(loaded.Profile.ApplicationName))throw new InvalidDataException("Profile identity incomplete.");
            return new(name,path,time,true,"Application: "+loaded.Profile.ApplicationName+" | "+loaded.Profile.TargetMode+" / "+loaded.Profile.TargetHost+" / "+loaded.Profile.SiteName+" / "+IisProfileBinding.From(loaded.Profile).Endpoint,hash,loaded.Profile,loaded.SourceLocked);
        }
        catch(Exception ex){return new(name,path,time,false,SecretRedactor.Redact(ex.Message),hash,null,false);}
    }
    private RecentProject[] Scan(string folder)
    {
        if(!Directory.Exists(folder))return [];
        DeploymentPathSafety.Normalize(folder);
        return Directory.EnumerateFiles(folder,"*.json",SearchOption.TopDirectoryOnly).Select(ReadEntry).ToArray();
    }
    private void CheckUnchanged(RecentProject entry)
    {
        DeploymentPathSafety.Normalize(entry.Path);
        if(entry.FileHash.Length==0||!File.Exists(entry.Path)||WorkspaceSynchronizer.Hash(entry.Path)!=entry.FileHash)
            throw new IOException("Profile changed or cannot be verified. Refresh the project list.");
    }
    private string Archive(RecentProject entry,string reason,string? identity=null)
    {
        CheckUnchanged(entry);
        var folder=DeploymentPathSafety.Normalize(Path.Combine(ArchiveFolder,reason,identity is null?"unclassified":Digest(identity)));
        Directory.CreateDirectory(folder);
        var destination=Path.Combine(folder,Guid.NewGuid().ToString("N")+"-"+Path.GetFileName(entry.Path));
        // Same-volume rename preserves original bytes; no recursive deletion.
        // On failure the original remains in its original location.
        File.Move(entry.Path,destination);
        if(WorkspaceSynchronizer.Hash(destination)!=entry.FileHash)
            throw new IOException("Archived profile bytes differ; original retained at "+destination);
        try
        {
            var use=UsePath(entry.Path);
            if(File.Exists(use))
            {
                DeploymentPathSafety.Normalize(use);
                File.Move(use,destination+".usage.json");
            }
        }
        catch(Exception ex){InternalDiagnostics.Record(ex,"Archive recent-use metadata");}
        return destination;
    }
    private string UniquePath(string fileName)
    {
        var p=RequireManagedPath(Path.Combine(ProfilesFolder,fileName));
        if(!File.Exists(p)&&!Directory.Exists(p))return p;
        return RequireManagedPath(Path.Combine(ProfilesFolder,Path.GetFileNameWithoutExtension(fileName)+"-"+Guid.NewGuid().ToString("N")[..8]+".json"));
    }
    private RecentProject CopyVerified(RecentProject entry,string destination)
    {
        CheckUnchanged(entry);
        var temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.Copy(entry.Path,temporary,false);
            if(WorkspaceSynchronizer.Hash(temporary)!=entry.FileHash)throw new IOException("Profile copy verification failed.");
            File.Move(temporary,destination);
            File.SetLastWriteTimeUtc(destination,File.GetLastWriteTimeUtc(entry.Path));
            var copy=ReadEntry(destination);
            if(!copy.Valid||copy.FileHash!=entry.FileHash)throw new IOException("Migrated profile verification failed; original retained.");
            return copy;
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    private void PreserveLastUse(RecentProject chosen,RecentProject other)
    {
        // Recent-use ordering is ancillary: a sidecar failure must not block
        // access to otherwise valid profiles. Archive still preserves originals.
        try
        {
            var use=UsePath(chosen.Path);
            var latest=File.Exists(use)?File.GetLastWriteTimeUtc(use):chosen.LastUseUtc;
            if(other.LastUseUtc<=latest||other.LastUseUtc==DateTime.MinValue)return;
            RecordUseCore(chosen.Path,other.LastUseUtc);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            InternalDiagnostics.Record(ex,"Preserve migrated profile usage");
        }
    }
    private void Migrate()
    {
        // Canonical explicit profile always wins over an automatic legacy
        // snapshot for the SAME complete deployment identity. Never select by name alone.
        var canonical=Scan(ProfilesFolder).ToList();
        var duplicates=canonical.Where(x=>x.Valid&&x.Profile is not null&&Identity(x.Profile)!=null)
            .GroupBy(x=>Identity(x.Profile!)!,StringComparer.Ordinal).Where(g=>g.Count()>1).ToArray();
        foreach(var group in duplicates)
        {
            var ordered=group.OrderByDescending(x=>File.GetLastWriteTimeUtc(x.Path)).ThenBy(x=>x.Path,StringComparer.OrdinalIgnoreCase).ToArray();
            var chosen=ordered[0];
            foreach(var other in ordered.Skip(1))
            {
                CheckUnchanged(chosen);
                PreserveLastUse(chosen,other);
                Archive(other,SameSettings(chosen,other)?"DuplicateProfiles":"DifferentSettings",group.Key);
                canonical.Remove(other);
            }
        }
        foreach(var entry in Scan(data.LegacyProjects).OrderByDescending(x=>x.LastUseUtc).ThenBy(x=>x.Path,StringComparer.OrdinalIgnoreCase))
        {
            if(!entry.Valid||entry.Profile is null)
            {
                // Archive malformed but readable files; unreadable originals remain
                // untouched for manual recovery. Never adopt invalid settings.
                if(entry.FileHash.Length>0)Archive(entry,"InvalidLegacy");
                continue;
            }
            var identity=Identity(entry.Profile);
            // Exact bytes also make an interrupted copy/archive retry idempotent.
            var match=canonical.FirstOrDefault(x=>x.Valid&&x.FileHash==entry.FileHash)
                ?? (identity is null?null:canonical.SingleOrDefault(x=>x.Valid&&x.Profile is not null&&Identity(x.Profile)==identity));
            if(match is null)
            {
                // Incomplete identities are never merged. Preserve them as separate
                // profiles rather than guessing from the filename or app name.
                match=CopyVerified(entry,UniquePath(Path.GetFileName(entry.Path)));
                canonical.Add(match);
            }
            CheckUnchanged(match);
            PreserveLastUse(match,entry);
            Archive(entry,SameSettings(match,entry)?"LegacyProjects":"DifferentSettings",identity);
        }
    }

    internal IReadOnlyList<RecentProject> List()=>Locked(()=>
    {
        Migrate();
        return ListCurrentCore();
    });

    // An explicit Delete must not run the legacy migration/archive pipeline.
    internal IReadOnlyList<RecentProject> ListCurrent()=>Locked(ListCurrentCore);

    // A destructive read barrier: neither migrate nor discard unverifiable profiles.
    internal IReadOnlyList<DeploymentProfile> ReadDiagnosticProtectionProfiles()
        => Locked<IReadOnlyList<DeploymentProfile>>(() =>
        {
            var profiles = new List<DeploymentProfile>();
            void ReadVerifiedDirectory(string folder, bool optional)
            {
                var safe = DeploymentPathSafety.Normalize(folder);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(safe); }
                catch (FileNotFoundException) when (optional) { return; }
                catch (DirectoryNotFoundException) when (optional) { return; }
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unable to verify saved profile directory before clearing diagnostics.");
                foreach (var path in Directory.EnumerateFiles(safe, "*.json", SearchOption.TopDirectoryOnly))
                {
                    var entry = ReadEntry(path);
                    if (!entry.Valid || entry.Profile is null)
                        throw new IOException("Unable to verify saved profile before clearing diagnostics: " + entry.Name + ". " + entry.Detail);
                    profiles.Add(entry.Profile);
                }
            }

            ReadVerifiedDirectory(ProfilesFolder, optional: false);
            ReadVerifiedDirectory(LegacyFolder, optional: true);
            return profiles;
        }, ensureProfilesFolder: false);

    private IReadOnlyList<RecentProject> ListCurrentCore()
    {
        // Usage sidecars never add entries or resurrect a removed project.
        return Scan(ProfilesFolder).Select(entry=>
        {
            var id=entry.Profile is null?null:Identity(entry.Profile);
            if(id is not null&&Directory.Exists(Path.Combine(ArchiveFolder,"DifferentSettings",Digest(id))))
                return entry with{Detail=entry.Detail+" | Other saved settings archived; review before deploy."};
            return entry;
        }).OrderByDescending(x=>x.LastUseUtc).ThenBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal string Import(string path)=>Locked(()=>
    {
        var entry=ReadEntry(DeploymentPathSafety.Normalize(path));
        if(!entry.Valid||entry.Profile is null)throw new InvalidDataException(entry.Detail);
        Migrate();
        var active=Scan(ProfilesFolder);
        var direct=active.SingleOrDefault(x=>SamePath(x.Path,entry.Path));
        if(direct is not null)return direct.Path;
        var identical=active.FirstOrDefault(x=>x.Valid&&x.FileHash==entry.FileHash);
        if(identical is not null)return identical.Path;
        var id=Identity(entry.Profile);
        var match=id is null?null:active.SingleOrDefault(x=>x.Valid&&x.Profile is not null&&Identity(x.Profile)==id);
        if(match is not null)
        {
            if(SameSettings(match,entry))return match.Path;
            throw new IOException("This deployment already has a managed profile: "+match.Path+". Settings differ. Open the managed profile and review/import the differences explicitly; neither file was overwritten.");
        }
        return CopyVerified(entry,UniquePath(Path.GetFileName(entry.Path))).Path;
    });

    internal void Save(string path,DeploymentProfile profile,bool sourceLocked,string? expectedFileHash)=>Locked(()=>
    {
        Migrate();
        path=RequireManagedPath(path);
        var current=File.Exists(path)?WorkspaceSynchronizer.Hash(path):null;
        if(current!=expectedFileHash)throw new IOException("Profile changed while saving. Reload before editing.");
        var identity=Identity(profile);
        if(identity is not null&&Scan(ProfilesFolder).Any(x=>x.Valid&&x.Profile is not null&&!SamePath(x.Path,path)&&Identity(x.Profile)==identity))
            throw new IOException("A profile for this deployment already exists. Open that project instead of creating a duplicate.");
        if(current is not null)
        {
            var old=ReadEntry(path);
            if(!old.Valid)throw new IOException("Refusing to overwrite an invalid profile.");
            // File content already authorized by the caller's expected hash.
        }
        WizardForm.WriteVerifiedProjectProfileFile(path,profile,sourceLocked);
        var check=ReadEntry(path);
        if(!check.Valid||check.Profile is null)throw new IOException("Saved profile could not be read: "+check.Detail);
        WizardForm.VerifyProjectProfile(profile,sourceLocked,(check.Profile,check.SourceLocked));
        try{RecordUseCore(path,DateTime.UtcNow);}catch(Exception ex){InternalDiagnostics.Record(ex,"Record saved project use");}
        return true;
    });

    internal void SaveByIdentity(DeploymentProfile profile)=>Locked(()=>
    {
        Migrate();
        var id=Identity(profile);
        var existing=id is null?null:Scan(ProfilesFolder).SingleOrDefault(x=>x.Valid&&x.Profile is not null&&Identity(x.Profile)==id);
        if(existing is not null)CheckUnchanged(existing);
        var name=string.Concat(profile.ApplicationName.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'-':c)).Trim();
        if(name.Length==0)throw new InvalidDataException("Application name required.");
        var path=existing?.Path??UniquePath(name+".json");
        WizardForm.WriteVerifiedProjectProfileFile(path,profile,existing?.SourceLocked??false);
        if(!ReadEntry(path).Valid)throw new IOException("Saved profile could not be verified.");
        try{RecordUseCore(path,DateTime.UtcNow);}catch(Exception ex){InternalDiagnostics.Record(ex,"Record saved project use");}
        return true;
    });

    internal void Delete(RecentProject entry)=>Locked(()=>
    {
        var path=RequireManagedPath(entry.Path);
        CheckUnchanged(entry);
        var fresh=ReadEntry(path);
        if(fresh.FileHash!=entry.FileHash)throw new IOException("Profile changed. Refresh first.");
        var id=fresh.Profile is null?null:Identity(fresh.Profile);
        // Do not migrate, copy, archive, or silently remove another profile.
        // If a concurrent legacy alias appeared, require an explicit refresh first
        // instead of allowing a deleted project to reappear on the next launch.
        if(Scan(ProfilesFolder).Concat(Scan(LegacyFolder)).Any(other=>
            !SamePath(other.Path,path) && (other.FileHash==fresh.FileHash ||
                (id is not null && other.Profile is not null && Identity(other.Profile)==id))))
            throw new IOException("Another saved profile with this identity exists. Refresh the project list before deleting.");
        CheckUnchanged(fresh);
        var use=UsePath(path);
        if(File.Exists(use)){DeploymentPathSafety.Normalize(use);File.Delete(use);}
        CheckUnchanged(fresh);
        File.Delete(path);
        if(File.Exists(path))throw new IOException("Profile could not be deleted.");
        return true;
    });

    internal string Rename(RecentProject entry,string newName)=>Locked(()=>
    {
        Migrate();RequireManagedPath(entry.Path);CheckUnchanged(entry);
        newName=newName.Trim();
        if(string.IsNullOrWhiteSpace(newName)||newName.IndexOfAny(Path.GetInvalidFileNameChars())>=0||newName.EndsWith('.'))
            throw new ArgumentException("Enter a valid profile file name.");
        var destination=RequireManagedPath(Path.Combine(ProfilesFolder,newName+".json"));
        if(SamePath(destination,entry.Path))return entry.Path;
        if(File.Exists(destination)||Directory.Exists(destination))throw new IOException("A profile with that file name already exists.");
        File.Move(entry.Path,destination);
        if(WorkspaceSynchronizer.Hash(destination)!=entry.FileHash)throw new IOException("Renamed file verification failed.");
        // The verified profile rename is complete. Usage metadata is best effort.
        try
        {
            RecordUseCore(destination,entry.LastUseUtc==DateTime.MinValue?DateTime.UtcNow:entry.LastUseUtc);
            var oldUse=UsePath(entry.Path);
            if(File.Exists(oldUse)){DeploymentPathSafety.Normalize(oldUse);File.Delete(oldUse);}
        }
        catch(Exception ex){InternalDiagnostics.Record(ex,"Update renamed profile usage");}
        return destination;
    });

    internal void RecordUse(string path)
    {
        try{Locked(()=>{RequireManagedPath(path);if(File.Exists(path))RecordUseCore(path,DateTime.UtcNow);return true;});}
        catch(Exception ex){InternalDiagnostics.Record(ex,"Record recent profile use");}
    }
    private void RecordUseCore(string path,DateTime utc)
    {
        Directory.CreateDirectory(DeploymentPathSafety.Normalize(UsesFolder));
        var target=UsePath(path);var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(new{path=Path.GetFullPath(path),usedUtc=utc}));
            File.SetLastWriteTimeUtc(temp,utc);
            File.Move(temp,target,overwrite:true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
