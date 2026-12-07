using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // V387: a narrow repair for a declared, application-named Windows default.
    // The deployer's existing target/mutation leases remain authoritative.
    private bool CanRepairDeclaredKeyring(DeploymentProfile profile, string path, bool security, string? relative)
    {
        if (!security || relative is null || _effectiveWindowsDefaultKeyring is null ||
            !string.Equals(relative, _effectiveWindowsDefaultKeyring, StringComparison.OrdinalIgnoreCase) ||
            profile.TargetMode != "Local Server" || profile.BuildMode != "Full IIS Deploy" ||
            profile.DeploymentLayout != "Single Folder" || profile.UseDefaultIisWebsite ||
            !IsDedicatedDefaultKeyring(profile.ApplicationName, relative))
            return false;
        return PathsEqual(path, ResolveWindowsKeyringDefault(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), relative));
    }

    private async Task PreflightSourceKeyringAclAsync(DeploymentProfile profile, string project, CancellationToken ct)
    {
        if (_iisAttempt is not { IsDisposed: false, Resolved: false } ||
            profile.BuildMode != "Full IIS Deploy" || profile.TargetMode != "Local Server") return;
        var source = Path.GetDirectoryName(Path.GetFullPath(project))
            ?? throw new IOException("Selected project directory is unavailable.");
        // Use the same old/new declaration resolution as activation. No
        // inspection of generated output, no SQL or credential writes.
        var actual = await GetSitePhysicalPathAsync(profile, ct);
        if (actual is null) return; // new pool identity is established after Publish
        var root = DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(actual));
        ValidatePersistentKeyring(profile, root, source);
        await PreflightSelectedKeyringAclAsync(profile, ct);
    }

    private async Task PreflightSelectedKeyringAclAsync(DeploymentProfile profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_effectiveKeyringPath)) return;
        var path = NormalizeKeyringPath(profile, _effectiveKeyringPath);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("KEYRING_ACL_PREFLIGHT: expected a plain external directory.");
        RequireOwnedIisTarget(profile, requireMutation: false);
        await RequireRecoveryRootOutsideIisAsync(path, ct);
        var pool = await ResolvePoolSidAsync(profile, ct);
        if (_effectiveSecurityKeyring && !pool.Value.StartsWith("S-1-5-82-", StringComparison.Ordinal))
            throw new IOException("KEYRING_ACL_PREFLIGHT: dedicated ApplicationPoolIdentity is required.");
        if (CanRepairDeclaredKeyring(profile, path, _effectiveSecurityKeyring, _effectiveWindowsDefaultKeyring))
        {
            using var plan = CaptureDedicatedKeyringAclPlan(path, pool, ct);
            _runner.Report($"[KEYRING][PREFLIGHT] directory and {plan.Files.Count} key/revocation files inspected; " +
                $"ACL changes planned={plan.Entries.Count(x => x.Changed)}; no ACL or key changed.");
        }
        else
        {
            DeploymentPathSafety.RequirePlainTree(path);
            var directory = new DirectoryInfo(path);
            RequirePrivateKeyAcl(directory.GetAccessControl(AccessControlSections.Access), pool);
            foreach (var item in directory.EnumerateDirectories("*", SearchOption.AllDirectories))
            { ct.ThrowIfCancellationRequested(); RequirePrivateKeyAcl(item.GetAccessControl(AccessControlSections.Access), pool); }
            foreach (var item in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            { ct.ThrowIfCancellationRequested(); RequirePrivateKeyAcl(item.GetAccessControl(AccessControlSections.Access), pool); }
        }
    }

    private sealed record KeyringAclEntry(string Path, bool Directory, string Before,
        FileSystemSecurity Proposed, bool Changed, string[] Removed);
    private sealed record KeyringFileSnapshot(string Path, FileStream Stream, string Hash);
    private sealed class DedicatedKeyringAclPlan : IDisposable
    {
        internal readonly string Root;
        internal readonly List<KeyringAclEntry> Entries = new();
        internal readonly List<KeyringFileSnapshot> Files = new();
        internal DedicatedKeyringAclPlan(string root) { Root = root; }
        public void Dispose() { foreach (var file in Files) file.Stream.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyringHandleInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadKeyringHandleInformation(SafeFileHandle handle, out KeyringHandleInformation information);

    private static bool IsSupportedKeyringFile(string name, string rootElement)
    {
        if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = name[..^4];
        if (rootElement == "key" && stem.StartsWith("key-", StringComparison.OrdinalIgnoreCase))
            return Guid.TryParseExact(stem[4..], "D", out _);
        if (rootElement == "revocation" && stem.StartsWith("revocation-", StringComparison.OrdinalIgnoreCase))
            return stem.Length > 11;
        return false;
    }

    private DedicatedKeyringAclPlan CaptureDedicatedKeyringAclPlan(string path, SecurityIdentifier pool, CancellationToken ct)
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
        if (!pool.Value.StartsWith("S-1-5-82-", StringComparison.Ordinal))
            throw new IOException("KEYRING_ACL_REPAIR: dedicated IIS pool SID required.");
        var plan = new DedicatedKeyringAclPlan(root);
        try
        {
            var directory = new DirectoryInfo(root);
            if ((directory.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("KEYRING_ACL_REPAIR: directory identity is unsafe.");
            long bytes = 0;
            foreach (var file in directory.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (plan.Files.Count >= 1024 || file is not FileInfo info ||
                    (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("KEYRING_ACL_REPAIR: unexpected directory, link or excessive keyring inventory; manual review required.");
                DeploymentPathSafety.Normalize(info.FullName);
                // Keep a read handle without write/delete sharing through ACL
                // application and verification; never open a key for writing.
                var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if (!ReadKeyringHandleInformation(stream.SafeFileHandle, out var identity))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    if (identity.Links != 1 || (identity.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new IOException("KEYRING_ACL_REPAIR: aliased or linked file is not eligible.");
                    if (stream.Length is < 1 or > 4194304 || (bytes = checked(bytes + stream.Length)) > 67108864)
                        throw new IOException("KEYRING_ACL_REPAIR: keyring file exceeds the bounded inspection policy.");
                    try
                    {
                        using var reader = XmlReader.Create(stream, new XmlReaderSettings
                        {
                            CloseInput = false, DtdProcessing = DtdProcessing.Prohibit,
                            XmlResolver = null, MaxCharactersInDocument = 4194304
                        });
                        reader.MoveToContent();
                        if (!IsSupportedKeyringFile(info.Name, reader.Name))
                            throw new IOException("KEYRING_ACL_REPAIR: unrecognized Data Protection file; no automatic ACL rewrite.");
                        while (reader.Read()) { ct.ThrowIfCancellationRequested(); }
                    }
                    catch (XmlException)
                    {
                        // Do not expose XML/key material in diagnostics.
                        throw new IOException("KEYRING_ACL_REPAIR: malformed key XML; manual review required.");
                    }
                    stream.Position = 0;
                    var hash = Convert.ToHexString(SHA256.HashData(stream));
                    plan.Entries.Add(PlanKeyringAcl(info.FullName, false,
                        info.GetAccessControl(AccessControlSections.Access), pool));
                    plan.Files.Add(new(info.FullName, stream, hash));
                }
                catch { stream.Dispose(); throw; }
            }
            // Files first, root last. Protected file DACLs cannot reacquire
            // the removed inherited public entries when root inheritance changes.
            plan.Entries.Add(PlanKeyringAcl(root, true,
                directory.GetAccessControl(AccessControlSections.Access), pool));
            foreach (var entry in plan.Entries)
                foreach (var rule in entry.Removed)
                    _runner.Report("[KEYRING][ACL PLAN] " + (entry.Directory ? "directory" : "key file") + "; remove " + rule);
            return plan;
        }
        catch { plan.Dispose(); throw; }
    }

    private static KeyringAclEntry PlanKeyringAcl(string path, bool directory, FileSystemSecurity acl, SecurityIdentifier pool)
    {
        var before = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var removed = RepairDedicatedKeyringAcl(acl, pool, directory);
        return new(path, directory, before, acl,
            before != acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access), removed);
    }

    // Pure ACL planner. Convert inherited non-public allow ACEs to explicit
    // ACEs before removing the exact public allowances, preserving their
    // masks and inheritance flags. Denies, foreign pool grants and unusual
    // ACE types are not silently rewritten.
    internal static string[] RepairDedicatedKeyringAcl(FileSystemSecurity acl, SecurityIdentifier pool, bool directory)
    {
        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        var dacl = raw.DiscretionaryAcl;
        if (dacl is null || !acl.AreAccessRulesCanonical)
            throw new IOException("KEYRING_ACL_REPAIR: null or noncanonical DACL; manual review required.");
        var removed = new List<string>();
        var hasDeny = false;
        for (var i = 0; i < dacl.Count; i++)
        {
            if (dacl[i] is not CommonAce ace || ace.IsCallback ||
                ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw new IOException("KEYRING_ACL_REPAIR: unsupported ACL entry; manual review required.");
            if (IsForeignKeyringPool(ace.SecurityIdentifier, pool))
                throw new IOException("KEYRING_ACL_REPAIR: another application-pool SID is present; ACL retained.");
            if (ace.AceQualifier == AceQualifier.AccessDenied)
            {
                hasDeny = true;
                if (IsBroadKeyringSid(ace.SecurityIdentifier) || ace.SecurityIdentifier.Equals(pool))
                    throw new IOException("KEYRING_ACL_REPAIR: a deny rule may affect the selected pool; ACL retained.");
            }
            else if (IsBroadKeyringSid(ace.SecurityIdentifier))
                removed.Add($"SID={ace.SecurityIdentifier.Value}; mask=0x{ace.AccessMask:X8}; inherited={(ace.AceFlags & AceFlags.Inherited) != 0}");
        }
        var inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        if (removed.Count > 0)
        {
            if (hasDeny) throw new IOException("KEYRING_ACL_REPAIR: mixed deny/public ACL requires manual review; no automatic rewrite.");
            for (var i = dacl.Count - 1; i >= 0; i--)
            {
                var ace = (CommonAce)dacl[i];
                if (IsBroadKeyringSid(ace.SecurityIdentifier)) dacl.RemoveAce(i);
                else ace.AceFlags &= ~AceFlags.Inherited;
            }
            raw.SetFlags((raw.ControlFlags | ControlFlags.DiscretionaryAclProtected) &
                ~ControlFlags.DiscretionaryAclAutoInheritRequired);
            var binary = new byte[raw.BinaryLength];
            raw.GetBinaryForm(binary, 0);
            acl.SetSecurityDescriptorBinaryForm(binary, AccessControlSections.Access);
            // Retain every non-public grant; ensure the management identities
            // can still inspect the ring after the public grant is removed.
            foreach (var admin in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(admin, null),
                    FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        }
        acl.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.Modify,
            inheritance, PropagationFlags.None, AccessControlType.Allow));
        RequirePoolModify(acl, pool);
        if (removed.Count > 0 && !acl.AreAccessRulesProtected)
            throw new IOException("KEYRING_ACL_REPAIR: public inheritance was not disabled.");
        return removed.ToArray();
    }

    private static FileSystemSecurity ReadPlannedKeyringAcl(KeyringAclEntry entry) => entry.Directory
        ? new DirectoryInfo(entry.Path).GetAccessControl(AccessControlSections.Access)
        : new FileInfo(entry.Path).GetAccessControl(AccessControlSections.Access);

    private static void RequireKeyringPlanInventory(DedicatedKeyringAclPlan plan)
    {
        DeploymentPathSafety.Normalize(plan.Root);
        var actual = Directory.EnumerateFileSystemEntries(plan.Root).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!actual.SequenceEqual(plan.Files.Select(x => x.Path).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new IOException("KEYRING_ACL_REPAIR: inventory changed; no new entry is authorized.");
    }

    private void ApplyDedicatedKeyringAclPlan(DedicatedKeyringAclPlan plan, SecurityIdentifier pool, CancellationToken ct)
    {
        RequireKeyringPlanInventory(plan);
        // Prevalidate the entire original snapshot before ANY ACL mutation.
        foreach (var entry in plan.Entries)
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(entry.Path);
            if (ReadPlannedKeyringAcl(entry).GetSecurityDescriptorSddlForm(AccessControlSections.Access) != entry.Before)
                throw new IOException("KEYRING_ACL_REPAIR: ACL changed since planning.");
        }
        var written = 0;
        try
        {
            foreach (var entry in plan.Entries.Where(x => x.Changed))
            {
                ct.ThrowIfCancellationRequested();
                DeploymentPathSafety.Normalize(entry.Path);
                if (ReadPlannedKeyringAcl(entry).GetSecurityDescriptorSddlForm(AccessControlSections.Access) != entry.Before)
                    throw new IOException("KEYRING_ACL_REPAIR: ACL changed before write.");
                if (entry.Directory) new DirectoryInfo(entry.Path).SetAccessControl((DirectorySecurity)entry.Proposed);
                else new FileInfo(entry.Path).SetAccessControl((FileSecurity)entry.Proposed);
                written++;
                var after = ReadPlannedKeyringAcl(entry);
                RequirePoolModify(after, pool);
                if (entry.Removed.Length > 0 && !after.AreAccessRulesProtected)
                    throw new IOException("KEYRING_ACL_REPAIR: public inheritance is still enabled.");
            }
            RequireKeyringPlanInventory(plan);
            foreach (var entry in plan.Entries)
                RequirePoolModify(ReadPlannedKeyringAcl(entry), pool);
            foreach (var file in plan.Files)
            {
                ct.ThrowIfCancellationRequested();
                file.Stream.Position = 0;
                if (Convert.ToHexString(SHA256.HashData(file.Stream)) != file.Hash)
                    throw new IOException("KEYRING_ACL_REPAIR: key bytes changed during the operation.");
            }
            _runner.Report($"[KEYRING] Private ACL verified; ACL entries updated={written}; key/revocation files preserved byte-for-byte={plan.Files.Count}.");
        }
        catch
        {
            // Never reintroduce a removed public grant to undo a partial
            // hardening. No key content is written or removed by this code.
            _runner.Report($"[KEYRING] ACL repair stopped after {written} ACL writes; existing key files retained; verify remaining ACLs before retry.");
            throw;
        }
    }
}
