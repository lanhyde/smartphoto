using Microsoft.UI.Xaml.Markup;

namespace SmartPhoto.Localization;

/// <summary>
/// XAML 里的界面文字：<c>Text="{l:T Text='还没有照片'}"</c>（docs/design/i18n-setup-wizard.md 第 3.2 节）。
/// 要区分意思时加 <c>Context='开关'</c>。要写 <c>Text=</c>，不能省。
/// </summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed partial class T : MarkupExtension
{
    public string Text { get; set; } = "";
    public string? Context { get; set; }

    protected override object ProvideValue() =>
        Context is { Length: > 0 } c ? Core.Localization.Loc.L(Text, c) : Core.Localization.Loc.L(Text);
}
