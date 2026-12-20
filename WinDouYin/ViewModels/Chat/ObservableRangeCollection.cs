using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace WinDouYin.ViewModels.Chat;

/// <summary>
/// 支持一次插入一段的集合。聊天历史填充按批放行，逐条 Insert 会让 ItemsRepeater
/// 和自定义虚拟化布局对同一批数据各刷新多次；这里只发一条 Add 通知。
/// </summary>
public sealed class ObservableRangeCollection<T> : ObservableCollection<T>
{
    /// <summary>
    /// 整批换内容只发一条 Reset。原先 <c>Clear()</c> 后再逐项 <c>Add</c>，
    /// ItemsRepeater 会为每一项各刷一次布局；最近贴纸这种十几格的页面，
    /// 一次切换就能叠出十几次无效 measure。
    /// </summary>
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();
        if (Items is List<T> list)
        {
            list.Clear();
            list.AddRange(items);
        }
        else
        {
            Items.Clear();
            foreach (T item in items)
            {
                Items.Add(item);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return;
        }

        if (index < 0 || index > Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        CheckReentrancy();
        if (Items is List<T> list)
        {
            list.InsertRange(index, items);
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
            {
                Items.Insert(index + i, items[i]);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Add,
            items.ToList(),
            index));
    }

    /// <summary>整表清空后由聊天页释放路径调用，把 List 的底层数组容量缩回，别让大历史长期占着容量。</summary>
    public void TrimExcess()
    {
        if (Items is List<T> list)
        {
            list.TrimExcess();
        }
    }
}
