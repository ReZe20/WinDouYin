namespace WinDouYin.Service;

/// <summary>
/// 进程级接口活动计数。只统计经过 <see cref="NetworkActivityHandler"/> 的 API 请求；
/// 图片、视频分片和 WebView 各自走别的网络栈，不计入这里。
/// </summary>
public static class NetworkActivity
{
    private static readonly object Gate = new();
    private static int _active;

    public static event Action<bool>? BusyChanged;

    public static bool IsBusy
    {
        get
        {
            lock (Gate)
            {
                return _active > 0;
            }
        }
    }

    public static IDisposable Track()
    {
        bool becameBusy;
        lock (Gate)
        {
            becameBusy = ++_active == 1;
        }

        if (becameBusy)
        {
            Notify(true);
        }

        return new Lease();
    }

    private static void Release()
    {
        bool becameIdle;
        lock (Gate)
        {
            if (_active == 0)
            {
                return;
            }

            becameIdle = --_active == 0;
        }

        if (becameIdle)
        {
            Notify(false);
        }
    }

    private static void Notify(bool busy)
    {
        Action<bool>? handlers = BusyChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<bool> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(busy);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"[NetworkActivity] {exception.Message}");
            }
        }
    }

    private sealed class Lease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Release();
            }
        }
    }
}

/// <summary>挂在 DouyinClient 的 HttpClient 上，只负责把接口请求的起止报给 <see cref="NetworkActivity"/>。</summary>
public sealed class NetworkActivityHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using IDisposable lease = NetworkActivity.Track();
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
