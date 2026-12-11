var root = Path.Combine(Path.GetTempPath(), "gwd-cli-backup-fixture");
var engine = Path.Combine(root, "engine", "20261211-160000");
var legacy = Path.Combine(root, "legacy", "20261211-160000");
var other = Path.Combine(root, "engine", "20261211-150000");
var samePathAlias = Path.Combine(root, "engine", ".", "20261211-160000");
void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

Check(BackupSelection.Select([engine, legacy, other], "20261211-160000") == (null, true), "same name in two backup roots is ambiguous");
Check(BackupSelection.Select([legacy, engine, other], "20261211-160000") == (null, true), "newest-first ordering does not choose between duplicate names");
Check(BackupSelection.Select([engine, samePathAlias], "20261211-160000") == (engine, false), "repeat enumeration of one path is not a second backup");
Check(BackupSelection.Select([engine, legacy, other], "20261211-150000") == (other, false), "unique named backup found");
Check(BackupSelection.Select([engine, legacy, other], "LATEST") == (engine, false), "latest still uses newest-first order");
Check(BackupSelection.Select([engine, legacy], "missing") == (null, false), "unknown name is not a fallback");
