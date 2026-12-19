using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;

namespace AgentGuard.App;

/// <summary>表格列定义。Tag 列显示为彩色标签，颜色取自行对象上名为 BrushPath 的属性。</summary>
public sealed record Col(string Header, string Path, double Width = double.NaN, bool Star = false, bool Wrap = false, string? BrushPath = null, bool Mono = false);

/// <summary>构造界面元素的小工具集。页面用代码搭建，样式集中在 App.xaml。</summary>
public static class Ui
{
    public static Brush B(string key) => (Brush)Application.Current.Resources[key];
    public static FontFamily Font(string key) => (FontFamily)Application.Current.Resources[key];
    private static Style S(string key) => (Style)Application.Current.Resources[key];

    public static TextBlock Text(string? s, double size = 13, string brush = "TextBrush", bool bold = false, bool wrap = true, bool mono = false)
    {
        var t = new TextBlock
        {
            Text = s ?? "", FontSize = size, Foreground = B(brush), TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, FontFamily = Font(mono ? "MonoFont" : "UiFont"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!wrap) t.TextTrimming = TextTrimming.CharacterEllipsis;
        return t;
    }

    public static TextBlock Sub(string? s, double size = 12) => Text(s, size, "SubTextBrush");
    public static TextBlock H2(string s) { var t = Text(s, 15, bold: true); t.Margin = new Thickness(0, 0, 0, 8); return t; }
    public static TextBlock Icon(string glyph, double size = 15, string brush = "SubTextBrush") =>
        new() { Text = glyph, FontFamily = Font("IconFont"), FontSize = size, Foreground = B(brush), VerticalAlignment = VerticalAlignment.Center };

    public static T M<T>(this T e, double l = 0, double t = 0, double r = 0, double b = 0) where T : FrameworkElement { e.Margin = new Thickness(l, t, r, b); return e; }
    public static T W<T>(this T e, double width) where T : FrameworkElement { e.Width = width; return e; }
    public static T Tip<T>(this T e, string tip) where T : FrameworkElement { e.ToolTip = tip; return e; }

    public static StackPanel Row(params UIElement?[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var c in children) if (c != null) p.Children.Add(c);
        return p;
    }

    public static WrapPanel Wrap(params UIElement?[] children)
    {
        var p = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in children) if (c != null) p.Children.Add(c);
        return p;
    }

    public static StackPanel Stack(params UIElement?[] children)
    {
        var p = new StackPanel();
        foreach (var c in children) if (c != null) p.Children.Add(c);
        return p;
    }

    /// <summary>卡片：带标题的圆角面板。</summary>
    public static Border Card(string? title, UIElement content, string? subtitle = null, UIElement? headerRight = null)
    {
        var body = new StackPanel();
        if (title != null)
        {
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, subtitle == null ? 10 : 2) };
            if (headerRight != null) { DockPanel.SetDock(headerRight, Dock.Right); head.Children.Add(headerRight); }
            head.Children.Add(Text(title, 14.5, bold: true));
            body.Children.Add(head);
            if (subtitle != null) body.Children.Add(Sub(subtitle).M(0, 0, 0, 10));
        }
        body.Children.Add(content);
        return new Border
        {
            Background = B("CardBrush"), BorderBrush = B("LineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 0, 0, 14), Child = body,
        };
    }

    /// <summary>彩色标签。底色是同色的低透明度，文字是纯色。</summary>
    public static Border Chip(string text, string brushKey = "GreyBrush", double size = 11.5)
    {
        var brush = (SolidColorBrush)B(brushKey);
        return new Border
        {
            Background = new SolidColorBrush(brush.Color) { Opacity = 0.16 }, BorderBrush = new SolidColorBrush(brush.Color) { Opacity = 0.55 },
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1.5, 7, 2), Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.SemiBold, Foreground = brush, FontFamily = Font("UiFont") },
        };
    }

    /// <summary>横幅。kind: info / warn / error / sim。</summary>
    public static Border Banner(string text, string kind = "info", UIElement? right = null, bool large = false)
    {
        string key = kind switch { "warn" => "AmberBrush", "error" => "RedBrush", "sim" => "TealBrush", _ => "BlueBrush" };
        string glyph = kind switch { "warn" => "\uE7BA", "error" => "\uEA39", "sim" => "\uE9F5", _ => "\uE946" };
        var brush = (SolidColorBrush)B(key);
        var dock = new DockPanel();
        if (right != null) { DockPanel.SetDock(right, Dock.Right); dock.Children.Add(right); }
        var icon = Icon(glyph, large ? 20 : 15, key).M(0, 0, 10, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        dock.Children.Add(Text(text, large ? 15 : 12.5, bold: large));
        return new Border
        {
            Background = new SolidColorBrush(brush.Color) { Opacity = 0.11 }, BorderBrush = new SolidColorBrush(brush.Color) { Opacity = 0.6 },
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, large ? 11 : 8, 12, large ? 11 : 8),
            Margin = new Thickness(0, 0, 0, 12), Child = dock,
        };
    }

    public static Button Btn(string text, Action onClick, string style = "Btn")
    {
        var b = new Button { Content = text, Style = S(style) };
        b.Click += (_, _) =>
        {
            try { onClick(); }
            catch (Exception ex) { Shell.Error("操作失败", ex); }
        };
        return b;
    }

    /// <summary>异步按钮：运行期间禁用自己，异常以对话框显示，不会让界面崩溃。</summary>
    public static Button BtnAsync(string text, Func<Task> onClick, string style = "Btn")
    {
        var b = new Button { Content = text, Style = S(style) };
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await onClick(); }
            catch (OperationCanceledException) { Shell.Toast("操作已取消"); }
            catch (Exception ex) { Shell.Error("操作失败", ex); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    public static TextBox Input(string text = "", double width = 220, string? placeholder = null)
    {
        var t = new TextBox { Text = text, Width = width, FontSize = 13, Margin = new Thickness(0, 0, 8, 6), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, FontFamily = Font("UiFont") };
        if (placeholder != null) t.ToolTip = placeholder;
        return t;
    }

    public static ComboBox Combo<T>(IEnumerable<T> items, Func<T, string> label, T? selected = default, double width = 220)
    {
        var c = new ComboBox { Width = width, FontSize = 13, Margin = new Thickness(0, 0, 8, 6), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, FontFamily = Font("UiFont") };
        foreach (var i in items)
        {
            var item = new ComboBoxItem { Content = label(i), Tag = i };
            c.Items.Add(item);
            if (selected != null && EqualityComparer<T>.Default.Equals(i, selected)) c.SelectedItem = item;
        }
        if (c.SelectedItem == null && c.Items.Count > 0) c.SelectedIndex = 0;
        return c;
    }

    public static T? Selected<T>(this ComboBox c) => c.SelectedItem is ComboBoxItem { Tag: T t } ? t : default;

    public static CheckBox Check(string text, bool isChecked = false)
        => new() { Content = text, IsChecked = isChecked, FontSize = 13, Margin = new Thickness(0, 0, 14, 4), Foreground = B("TextBrush"), FontFamily = Font("UiFont"), VerticalAlignment = VerticalAlignment.Center };

    /// <summary>只读的等宽文本框，用于真实的程序输出、生成的配置文件、差异等。</summary>
    public static TextBox Mono(string text, double maxHeight = 320, double minHeight = 0)
        => new()
        {
            Text = text, IsReadOnly = true, FontFamily = Font("MonoFont"), FontSize = 12.2, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = maxHeight, MinHeight = minHeight, Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x19)), Foreground = B("TextBrush"),
            BorderBrush = B("LineBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 8),
        };

    /// <summary>左右两列的键值表。</summary>
    public static Grid KeyValues(params (string Key, string? Value)[] rows) => KeyValues(150, rows.Select(r => (r.Key, (UIElement)Text(r.Value ?? "—"))).ToArray());

    public static Grid KeyValues(double keyWidth, params (string Key, UIElement Value)[] rows)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(keyWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < rows.Length; i++)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = Sub(rows[i].Key, 12.5).M(0, 3, 12, 3);
            k.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(k, i); g.Children.Add(k);
            var v = rows[i].Value;
            if (v is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(v, i); Grid.SetColumn(v, 1); g.Children.Add(v);
        }
        return g;
    }

    /// <summary>若干等宽列。</summary>
    public static Grid Columns(params UIElement[] children)
    {
        var g = new Grid();
        for (int i = 0; i < children.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (children[i] is FrameworkElement fe && i < children.Length - 1) fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, 14, fe.Margin.Bottom);
            Grid.SetColumn(children[i], i);
            g.Children.Add(children[i]);
        }
        return g;
    }

    /// <summary>左窄右宽的两栏。</summary>
    public static Grid Split(UIElement left, UIElement right, double leftWidth = 300)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (left is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 14, 0);
        Grid.SetColumn(right, 1);
        g.Children.Add(left); g.Children.Add(right);
        return g;
    }

    public static DataGrid Table(IEnumerable? items, params Col[] cols) => Table(items, 420, cols);

    public static DataGrid Table(IEnumerable? items, double maxHeight, params Col[] cols)
    {
        var g = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.None, CanUserAddRows = false, CanUserDeleteRows = false, CanUserResizeRows = false,
            CanUserReorderColumns = false, SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            Background = Brushes.Transparent, RowBackground = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = B("TextBrush"),
            ColumnHeaderStyle = S("GridHeader"), CellStyle = S("GridCell"), RowStyle = S("GridRow"), FontSize = 12.5, FontFamily = Font("UiFont"),
            MaxHeight = maxHeight, RowHeaderWidth = 0, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            EnableRowVirtualization = true,
        };
        VirtualizingPanel.SetScrollUnit(g, ScrollUnit.Pixel);
        foreach (var c in cols)
        {
            DataGridColumn col;
            if (c.BrushPath != null)
            {
                col = new DataGridTemplateColumn { CellTemplate = TagTemplate(c.Path, c.BrushPath), SortMemberPath = c.Path };
            }
            else
            {
                var style = new Style(typeof(TextBlock));
                style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, c.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap));
                style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, c.Wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis));
                style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
                if (c.Mono) style.Setters.Add(new Setter(TextBlock.FontFamilyProperty, Font("MonoFont")));
                col = new DataGridTextColumn { Binding = new Binding(c.Path) { Mode = BindingMode.OneWay }, ElementStyle = style };
            }
            col.Header = c.Header;
            col.Width = c.Star ? new DataGridLength(1, DataGridLengthUnitType.Star) : double.IsNaN(c.Width) ? DataGridLength.Auto : new DataGridLength(c.Width);
            if (c.Star) col.MinWidth = 160;
            g.Columns.Add(col);
        }
        g.ItemsSource = items;
        return g;
    }

    private static DataTemplate TagTemplate(string textPath, string brushPath)
    {
        string xaml =
            "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" +
            "<Grid HorizontalAlignment=\"Left\" VerticalAlignment=\"Center\">" +
            "<Grid.Style><Style TargetType=\"Grid\"><Style.Triggers>" +
            $"<DataTrigger Binding=\"{{Binding {textPath}}}\" Value=\"\"><Setter Property=\"Visibility\" Value=\"Collapsed\"/></DataTrigger>" +
            $"<DataTrigger Binding=\"{{Binding {textPath}}}\" Value=\"{{x:Null}}\"><Setter Property=\"Visibility\" Value=\"Collapsed\"/></DataTrigger>" +
            "</Style.Triggers></Style></Grid.Style>" +
            $"<Border Background=\"{{Binding {brushPath}}}\" Opacity=\"0.17\" CornerRadius=\"4\"/>" +
            $"<TextBlock Margin=\"7,2,7,2.5\" Text=\"{{Binding {textPath}}}\" Foreground=\"{{Binding {brushPath}}}\" FontSize=\"11.5\" FontWeight=\"SemiBold\"/>" +
            "</Grid></DataTemplate>";
        return (DataTemplate)XamlReader.Parse(xaml);
    }

    public static ListBox List(double maxHeight = 420)
        => new()
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), ItemContainerStyle = S("PlainItem"), MaxHeight = maxHeight,
            Foreground = B("TextBrush"), FontFamily = Font("UiFont"),
        };

    /// <summary>带说明文字的输入项，右侧留出间距，避免相邻说明文字挤在一起。</summary>
    public static StackPanel Field(string label, UIElement control) => Stack(Sub(label), control).M(0, 0, 14, 0);

    public static UIElement Empty(string text) => Sub(text, 12.5).M(0, 4, 0, 4);

    /// <summary>占满一行的分隔线。</summary>
    public static Border Line() => new() { Height = 1, Background = B("LineBrush"), Margin = new Thickness(0, 10, 0, 10) };

    /// <summary>大数字 + 说明，用于总览的今日统计。</summary>
    public static StackPanel Stat(string value, string label, string brush = "TextBrush")
        => Stack(Text(value, 26, brush, bold: true), Sub(label)).M(0, 0, 28, 0);
}
