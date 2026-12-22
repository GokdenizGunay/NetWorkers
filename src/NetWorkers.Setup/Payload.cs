using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NetWorkers.Setup;

/// <summary>
/// Exe'nin içindeki uygulama dosyaları. Diskten değil, çalışan exe'nin belleğe eşlenmiş görüntüsünden okunur: dosya sonradan değiştirilse
/// bile yönetici yetkisiyle kurulan, UAC'de onaylanan içeriktir. Kaynak: [32 bayt SHA-256][Brotli: (yol, uzunluk, veri)*].
/// </summary>
internal static unsafe class Payload
{
    private const int RtRcData = 10;
    private const string Name = "PAYLOAD";

    public static bool Exists => Native.FindResource(IntPtr.Zero, Name, RtRcData) != IntPtr.Zero;

    public static void Extract(string directory, Action<double>? progress = null)
    {
        var info = Native.FindResource(IntPtr.Zero, Name, RtRcData);
        if (info == IntPtr.Zero) throw new InvalidDataException("Kurulum dosyası eksik.");
        var data = (byte*)Native.LockResource(Native.LoadResource(IntPtr.Zero, info));
        long size = Native.SizeofResource(IntPtr.Zero, info);
        if (data == null || size < 33) throw new InvalidDataException("Kurulum dosyası eksik.");
        if (!SHA256.HashData(new ReadOnlySpan<byte>(data + 32, checked((int)size - 32))).AsSpan().SequenceEqual(new ReadOnlySpan<byte>(data, 32)))
            throw new InvalidDataException("Kurulum dosyası bozuk. Yeniden indirin.");

        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        using var packed = new UnmanagedMemoryStream(data + 32, size - 32);
        using var brotli = new BrotliStream(packed, CompressionMode.Decompress);
        using var reader = new BinaryReader(brotli, Encoding.UTF8);
        var buffer = new byte[1 << 17];
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            var target = Path.GetFullPath(Path.Combine(root, reader.ReadString()));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Geçersiz dosya yolu");
            var left = reader.ReadInt64();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            while (left > 0)
            {
                var read = brotli.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (read == 0) throw new EndOfStreamException();
                file.Write(buffer, 0, read);
                left -= read;
            }
            progress?.Invoke((double)packed.Position / packed.Length);
        }
    }
}
