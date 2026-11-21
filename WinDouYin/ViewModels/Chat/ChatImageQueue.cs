using System.Threading.Channels;
using Microsoft.UI.Dispatching;

namespace WinDouYin.ViewModels.Chat;

internal readonly record struct ChatPhotoBytes(byte[] Plain, string CacheKey);

/// <summary>
/// 会话级图片串行泵。旧会话关闭时取消令牌并丢弃队列；正在下载/解密的图片收到取消后
/// 不再把结果写回行对象，避免第二次进入时排在上一次会话的图片后面。
/// </summary>
internal sealed partial class ChatImageQueue : IDisposable
{
    private static readonly Lazy<ChatImageQueue> SharedQueue = new(() => new ChatImageQueue());

    private readonly Channel<ChatMessageRow> _queue =
        Channel.CreateUnbounded<ChatMessageRow>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherQueue? _dispatcher;
    private readonly Task _pumpTask;
    private int _disposed;

    public ChatImageQueue()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _pumpTask = Task.Run(PumpAsync);
    }

    public static ChatImageQueue Shared => SharedQueue.Value;

    public CancellationToken Token => _lifetime.Token;

    public void Enqueue(ChatMessageRow row)
    {
        if (Volatile.Read(ref _disposed) == 0 && !_lifetime.IsCancellationRequested)
        {
            _queue.Writer.TryWrite(row);
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (ChatMessageRow row in _queue.Reader.ReadAllAsync(_lifetime.Token))
            {
                ChatPhotoBytes? photo;
                try
                {
                    photo = await row.ResolvePhotoBytesAsync(_lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    continue;
                }

                if (photo is null || _lifetime.IsCancellationRequested)
                {
                    continue;
                }

                await ApplyOnUiAsync(row, photo.Value).ConfigureAwait(false);
                await Task.Delay(12, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 单张图失败不能把整条泵停死；下一行继续。
        }
    }

    private async Task ApplyOnUiAsync(ChatMessageRow row, ChatPhotoBytes photo)
    {
        if (_dispatcher is null || _lifetime.IsCancellationRequested)
        {
            return;
        }

        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (!_lifetime.IsCancellationRequested)
                    {
                        row.ApplyPhotoBytes(photo, _lifetime.Token);
                    }
                }
                finally
                {
                    applied.TrySetResult();
                }
            }))
        {
            return;
        }

        await applied.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        _queue.Writer.TryComplete();
        _ = DisposeWhenPumpStopsAsync();
    }

    private async Task DisposeWhenPumpStopsAsync()
    {
        try
        {
            await _pumpTask.ConfigureAwait(false);
        }
        catch
        {
            // 泵自己的异常已经在 PumpAsync 内收口；这里只等它退出。
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
