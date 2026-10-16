namespace WinDouYin.ViewModels;

/// <summary>
/// 评论面板里的一行：昵称 + 正文 + 尾注（"赞 1.2w · 3小时前"）。
/// 只摆给 <c>x:Bind</c> 吃——字号/颜色全在 DataTemplate 里定，这里不带视图语义。
/// 用可写属性而不是 record 的位置参数（init-only）：XamlTypeInfo 生成器要给模板里的类型建 setter，init-only 会编译不过。
/// </summary>
public sealed class CommentRowViewModel
{
    public CommentRowViewModel(string author, string text, string meta)
    {
        Author = author;
        Text = text;
        Meta = meta;
    }

    /// <summary>昵称（报文里没有就由铺行的一方填个默认）。</summary>
    public string Author { get; set; }

    /// <summary>正文，原样（含换行）。</summary>
    public string Text { get; set; }

    /// <summary>尾注（点赞数与相对时间；没有赞时就只剩时间）。</summary>
    public string Meta { get; set; }
}
