using System.Text;

namespace AgentOS.Compiler.Packaging;

/// <summary>
/// Writes a ZIP archive whose bytes depend only on its entries (ADR-0045): entries in ordinal name order, stored without
/// compression, a fixed timestamp, and no attributes that vary by machine or runtime. The framework's writer records the
/// operating system and its own compression, so the same package would differ between Windows and Linux; this one does not.
/// </summary>
internal static class DeterministicZip
{
    private const ushort Version20 = 20;
    private const ushort Utf8Names = 0x0800;
    private const ushort Stored = 0;

    // 1980-01-01 00:00:00, the earliest time a ZIP can hold.
    private const ushort DosTime = 0;
    private const ushort DosDate = (1 << 5) | 1;

    public static byte[] Write(IReadOnlyDictionary<string, byte[]> entries)
    {
        using var output = new MemoryStream();
        using (var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            var central = new List<(byte[] Name, uint Crc, uint Size, uint Offset)>();
            foreach (var (name, data) in entries.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                var nameBytes = Encoding.UTF8.GetBytes(name);
                var crc = Crc32.Compute(data);
                var offset = checked((uint)output.Position);
                writer.Write(0x04034b50u);
                writer.Write(Version20);
                writer.Write(Utf8Names);
                writer.Write(Stored);
                writer.Write(DosTime);
                writer.Write(DosDate);
                writer.Write(crc);
                writer.Write((uint)data.Length);
                writer.Write((uint)data.Length);
                writer.Write(checked((ushort)nameBytes.Length));
                writer.Write((ushort)0);
                writer.Write(nameBytes);
                writer.Write(data);
                central.Add((nameBytes, crc, (uint)data.Length, offset));
            }

            var directoryStart = checked((uint)output.Position);
            foreach (var (name, crc, size, offset) in central)
            {
                writer.Write(0x02014b50u);
                writer.Write(Version20);
                writer.Write(Version20);
                writer.Write(Utf8Names);
                writer.Write(Stored);
                writer.Write(DosTime);
                writer.Write(DosDate);
                writer.Write(crc);
                writer.Write(size);
                writer.Write(size);
                writer.Write(checked((ushort)name.Length));
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write(0u);
                writer.Write(offset);
                writer.Write(name);
            }

            var directorySize = checked((uint)output.Position) - directoryStart;
            writer.Write(0x06054b50u);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write(checked((ushort)central.Count));
            writer.Write(checked((ushort)central.Count));
            writer.Write(directorySize);
            writer.Write(directoryStart);
            writer.Write((ushort)0);
        }

        return output.ToArray();
    }

    private static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        public static uint Compute(byte[] data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }

            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (var n = 0u; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }

                table[n] = c;
            }

            return table;
        }
    }
}
