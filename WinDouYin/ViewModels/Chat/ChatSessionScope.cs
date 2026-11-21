using WinDouYin.Contracts;

namespace WinDouYin.ViewModels.Chat;

/// <summary>
/// 一次聊天打开周期的唯一 owner。切换会话/返回列表时先取消它，所有跨 await 的聊天任务
/// 都拿同一个 Token；旧会话的网络、资料补齐和建行结果不会再落到新会话。
/// </summary>
internal sealed partial class ChatSessionScope : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();

    public ChatSessionScope(ImConversation conversation, int version)
    {
        Conversation = conversation;
        Version = version;
        Images = new ChatImageQueue();
    }

    public ImConversation Conversation { get; private set; }

    public int Version { get; }

    public CancellationToken Token => _lifetime.Token;

    public ChatImageQueue Images { get; }

    public bool IsCurrent(string conversationId) =>
        !_lifetime.IsCancellationRequested
        && string.Equals(Conversation.Id, conversationId, StringComparison.Ordinal);

    public void UpdateConversation(ImConversation conversation)
    {
        if (string.Equals(Conversation.Id, conversation.Id, StringComparison.Ordinal))
        {
            Conversation = conversation;
        }
    }

    public void Cancel()
    {
        if (!_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
        }
    }

    public void Dispose()
    {
        Cancel();
        Images.Dispose();
        // 已经发出的 CancellationToken 仍可能被网络/建行任务持有并读取。
        // Cancel 后立刻 Dispose 会让在飞任务撞上 ObjectDisposedException；这里没有
        // WaitHandle 等原生句柄，等这些任务自然结束后由 GC 收掉令牌源更安全。
    }
}
