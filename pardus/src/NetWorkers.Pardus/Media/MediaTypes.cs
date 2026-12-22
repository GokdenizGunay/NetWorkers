namespace NetWorkers.Media;

/// <summary>Bir ekranın masaüstündeki konumu ve boyutu (piksel).</summary>
public sealed record MonitorInfo(int Index, int X, int Y, int Width, int Height, bool Primary);

/// <summary>Sistem imlecinin görüntüsü (öncelenmiş alfa BGRA) ve sıcak noktası. Windows sürümüyle aynı biçim.</summary>
public sealed record CursorImage(int HotX, int HotY, int Width, int Height, byte[] Pixels);
