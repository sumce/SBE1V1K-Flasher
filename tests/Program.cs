using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using SBE1V1K.Core;

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}
static void MakeImage(string path, string board, bool includeRoot = true)
{
    using var stream = File.Create(path);
    using var writer = new TarWriter(stream, TarEntryFormat.Ustar);
    const string prefix = "sysupgrade-askey_sbe1v1k/";
    void Write(string name, byte[] content)
    {
        using var data = new MemoryStream(content);
        var entry = new UstarTarEntry(TarEntryType.RegularFile, prefix + name) { DataStream = data };
        writer.WriteEntry(entry);
    }
    Write("CONTROL", Encoding.UTF8.GetBytes("BOARD=" + board + "\n"));
    Write("kernel", new byte[100]);
    if (includeRoot) Write("root", new byte[200]);
}
var tmp = Path.Combine(Path.GetTempPath(), "sbe-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmp);
try
{
    string valid = Path.Combine(tmp, "valid.bin");
    MakeImage(valid, "askey_sbe1v1k");
    var report = await Inspection.InspectFirmwareAsync(valid);
    var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(valid))).ToLowerInvariant();
    Check(report.StructureOk && report.KernelBytes == 100 && report.RootBytes == 200, "valid structure");
    Check(report.Sha256 == hash, "whole file SHA256");
    string wrong = Path.Combine(tmp, "wrong.bin");
    MakeImage(wrong, "other_board");
    Check(!(await Inspection.InspectFirmwareAsync(wrong)).StructureOk, "reject other board");
    string incomplete = Path.Combine(tmp, "incomplete.bin");
    MakeImage(incomplete, "askey_sbe1v1k", false);
    Check(!(await Inspection.InspectFirmwareAsync(incomplete)).StructureOk, "reject missing root");
    string malformed = Path.Combine(tmp, "bad.bin");
    File.WriteAllBytes(malformed, new byte[9]);
    Check(!(await Inspection.InspectFirmwareAsync(malformed)).StructureOk, "reject malformed image");
    string manifest = Path.Combine(tmp, "sha256sums");
    File.WriteAllText(manifest, $"{hash}  valid.bin\n");
    Check(Inspection.FindChecksum(manifest, "valid.bin") == hash, "match exact filename");
    Check(Inspection.FindChecksum(manifest, "al.bin") == null, "reject substring match");
    File.AppendAllText(manifest, $"{new string('0', 64)} *valid.bin\n");
    Check(Inspection.FindChecksum(manifest, "valid.bin") == null, "reject conflicting entries");
    Check(Inspection.ValidHash(hash) && !Inspection.ValidHash("abc"), "validate hash length");
    Check(FirmwareCatalog.IsCandidate("openwrt-qualcommbe-ipq95xx-askey_sbe1v1k-squashfs-sysupgrade.bin"), "accept SBE firmware");
    Check(!FirmwareCatalog.IsCandidate("sbe1v1k-chainloader.itb"), "exclude bootloader");
    Check(!FirmwareCatalog.IsCandidate("../askey_sbe1v1k-sysupgrade.bin"), "reject path-like filename");
    Check(!FirmwareCatalog.IsCandidate("other-board-sysupgrade.bin"), "exclude other board");
    Check(UpgradePolicy.HasPersistentOpenWrtRoot("askey,sbe1v1k", "/dev/mmcblk0p28 /overlay f2fs rw 0 0\noverlayfs:/overlay / overlay rw 0 0"), "persistent OpenWrt gate");
    Check(!UpgradePolicy.HasPersistentOpenWrtRoot("askey,sbe1v1k", "tmpfs / tmpfs rw 0 0"), "reject RAM root");
    Check(!UpgradePolicy.HasPersistentOpenWrtRoot("other", "/dev/mmcblk0p28 /overlay f2fs rw 0 0\noverlayfs:/overlay / overlay rw 0 0"), "reject other device");
    Check(UpgradePolicy.IsDirectAdapter("Up", "192.168.1.2"), "private link gate");
    Check(!UpgradePolicy.IsDirectAdapter("Up", "10.0.0.2"), "reject different link");
}
finally { Directory.Delete(tmp, true); }
