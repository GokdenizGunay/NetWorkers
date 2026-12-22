#:property PublishAot=false
#:property AllowUnsafeBlocks=true
// Uygulama klasörünü kurulum exe'sinin içine kaynak olarak ekler.
//   dotnet run tools/pack.cs -- <uygulama klasörü> <yüksüz kurulum exe> <çıktı exe> [sıkıştırma 0-11]
using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

var (app, stub, output) = (Path.GetFullPath(args[0]), args[1], args[2]);
var quality = args.Length > 3 ? int.Parse(args[3]) : 9;

using var packed = new MemoryStream();
packed.Write(new byte[32]);
var files = Directory.GetFiles(app, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
using (var brotli = new BrotliStream(packed, new BrotliCompressionOptions { Quality = quality }, leaveOpen: true))
using (var writer = new BinaryWriter(brotli, Encoding.UTF8, leaveOpen: true))
{
    writer.Write(files.Length);
    foreach (var file in files)
    {
        writer.Write(Path.GetRelativePath(app, file));
        writer.Write(new FileInfo(file).Length);
        writer.Flush();
        using var stream = File.OpenRead(file);
        stream.CopyTo(brotli, 1 << 20);
    }
}
var data = packed.ToArray();
SHA256.HashData(data.AsSpan(32)).CopyTo(data, 0);

File.Copy(stub, output, true);
var update = BeginUpdateResource(Path.GetFullPath(output), false);
if (update == 0) throw new Win32Exception();
if (!UpdateResource(update, 10, "PAYLOAD", 0, data, (uint)data.Length)) throw new Win32Exception();
if (!EndUpdateResource(update, false)) throw new Win32Exception();
Console.WriteLine($"{files.Length} dosya, {files.Sum(f => new FileInfo(f).Length) / 1048576.0:0} MB -> {new FileInfo(output).Length / 1048576.0:0.0} MB: {output}");

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint BeginUpdateResource(string file, bool deleteExisting);
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool UpdateResource(nint update, nint type, string name, ushort language, byte[] data, uint size);
[DllImport("kernel32.dll", SetLastError = true)] static extern bool EndUpdateResource(nint update, bool discard);
