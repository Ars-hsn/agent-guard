using System.Windows;
using System.Windows.Controls;
using AgentGuard.Runner;

namespace AgentGuard.App.Pages;

/// <summary>
/// 页面基类。默认每次显示时整页重建（无状态页面）；有输入状态的页面重写 <see cref="Show_"/>，只搭建一次并局部刷新。
/// </summary>
public abstract class PageBase : UserControl
{
    protected readonly StackPanel Root = new();
    protected static GuardRuntime Rt => Shell.Rt;
    /// <summary>是否随顶部计时器自动刷新（只有总览这类纯展示页面开启）。</summary>
    public virtual bool AutoRefresh => false;

    protected PageBase() { Content = Root; Focusable = false; }

    public virtual void Show_() => Rebuild();
    public virtual void OnTick() => Rebuild();

    protected void Rebuild()
    {
        Root.Children.Clear();
        try { Build(); }
        catch (Exception ex)
        {
            Shell.LogError(ex);
            Root.Children.Add(Ui.Banner("页面加载失败：" + ex.Message, "error"));
        }
    }

    protected abstract void Build();
    protected void Add(UIElement e) => Root.Children.Add(e);

    /// <summary>调用一个可能尚未实现或会抛异常的后端接口；失败时返回默认值并把原因交给 onError。</summary>
    protected static T? Try<T>(Func<T> f, Action<string>? onError = null)
    {
        try { return f(); }
        catch (Exception ex)
        {
            if (ex is not NotImplementedException) Shell.LogError(ex);
            onError?.Invoke(ex is NotImplementedException ? "后端接口尚未实现（接口桩）" : ex.Message);
            return default;
        }
    }

    protected static ContentControl Slot(UIElement? content = null) => new() { Content = content, Focusable = false };

    /// <summary>把一个要跨重建复用的元素从旧父容器里摘下来（WPF 不允许一个元素同时有两个父容器）。</summary>
    protected static T Detach<T>(T e) where T : FrameworkElement
    {
        switch (e.Parent)
        {
            case Panel p: p.Children.Remove(e); break;
            case ContentControl c: c.Content = null; break;
            case Decorator d: d.Child = null; break;
        }
        return e;
    }
}

public sealed class ErrorPage(Exception ex) : PageBase
{
    protected override void Build() => Add(Ui.Banner("这个页面无法创建：" + ex.Message, "error"));
}
