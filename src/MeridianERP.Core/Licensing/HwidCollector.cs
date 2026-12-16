using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace MeridianERP.Core.Licensing;

public static class HwidCollector
{
    public static HwidSnapshot CaptureLocal()
    {
        string machineName = Environment.MachineName;

        if (OperatingSystem.IsWindows())
        {
            string machineGuid = ReadWindowsMachineGuid() ?? "UNAVAILABLE";
            string firmwareUuid = ReadSmbiosSystemUuid() ?? "UNAVAILABLE";
            string volSerial = ReadSystemVolumeSerial() ?? "UNAVAILABLE";

            string mgHash = ShortSha256($"mg:{machineGuid}");
            string fwHash = ShortSha256($"fw:{firmwareUuid}");
            string vsHash = ShortSha256($"vs:{volSerial}");
            string combined = FullSha256($"v1|win|{machineGuid}|{firmwareUuid}|{volSerial}");

            return new HwidSnapshot(
                Hwid: $"HWID-{combined[..32].ToUpperInvariant()}",
                Platform: "Windows",
                MachineName: machineName,
                MachineGuidHash: mgHash,
                FirmwareUuidHash: fwHash,
                VolumeSerialHash: vsHash);
        }

        string linuxId = TryReadFile("/etc/machine-id") ?? TryReadFile("/var/lib/dbus/machine-id") ?? machineName;
        string linHash = ShortSha256($"lin:{linuxId}");
        string linCombined = FullSha256($"v1|lin|{linuxId}|{machineName}");

        return new HwidSnapshot(
            Hwid: $"HWID-{linCombined[..32].ToUpperInvariant()}",
            Platform: Environment.OSVersion.Platform.ToString(),
            MachineName: machineName,
            MachineGuidHash: linHash,
            FirmwareUuidHash: "LINUX-NA",
            VolumeSerialHash: "LINUX-NA");
    }

    private static string? ReadWindowsMachineGuid()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using RegistryKey? baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? crypto = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return crypto?.GetValue("MachineGuid")?.ToString()?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadSystemVolumeSerial()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            if (GetVolumeInformationW(root, null, 0, out uint serial, out _, out _, null, 0))
            {
                return serial.ToString("X8");
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? ReadSmbiosSystemUuid()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            const uint rsmb = 0x52534D42;
            uint size = GetSystemFirmwareTable(rsmb, 0, null, 0);
            if (size < 16 || size > 1024 * 1024) return null;

            byte[] buffer = new byte[size];
            uint read = GetSystemFirmwareTable(rsmb, 0, buffer, size);
            if (read < 8) return null;

            int offset = 8;
            while (offset + 4 <= read)
            {
                byte type = buffer[offset];
                byte len = buffer[offset + 1];
                if (len < 4 || offset + len > read) break;

                if (type == 1 && len >= 24)
                {
                    ReadOnlySpan<byte> uuid = buffer.AsSpan(offset + 8, 16);
                    return Convert.ToHexString(uuid);
                }

                offset += len;
                while (offset + 1 < read && !(buffer[offset] == 0 && buffer[offset + 1] == 0))
                {
                    offset++;
                }
                offset += 2;
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? TryReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FullSha256(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static string ShortSha256(string input) =>
        FullSha256(input)[..16];

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(
        uint firmwareTableProviderSignature,
        uint firmwareTableId,
        [Out] byte[]? pFirmwareTableBuffer,
        uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        uint nFileSystemNameSize);
}
