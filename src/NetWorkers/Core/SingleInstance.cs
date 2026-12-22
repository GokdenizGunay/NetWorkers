namespace NetWorkers.Core;

/// <summary>Tek örnek denetimi: başka bir yetkiyle çalışan örneğin kilidi açılamaz; bu da "çalışıyor" demektir.</summary>
public static class SingleInstance
{
    public static bool IsRunning(string mutexName)
    {
        try
        {
            if (!Mutex.TryOpenExisting(mutexName, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
