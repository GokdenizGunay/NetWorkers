namespace NetWorkers.Core;

/// <summary>
/// Arayüz iş parçacığına iş gönderme. Ağ ve oturum kodu arayüz çatısına bağlı değildir; uygulama açılışta
/// <see cref="Post"/>'u Avalonia'nın iş parçacığına bağlar. Testlerde (arayüz yokken) iş havuzda çalışır.
/// </summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class ThreadPoolDispatcher : IUiDispatcher
{
    public static readonly ThreadPoolDispatcher Instance = new();

    public void Post(Action action) => ThreadPool.QueueUserWorkItem(_ => action());
}
