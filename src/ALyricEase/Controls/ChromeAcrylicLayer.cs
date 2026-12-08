using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ALyricEase.Controls;

public sealed class ChromeAcrylicLayer : ExperimentalAcrylicBorder
{
    public ChromeAcrylicLayer()
    {
        IsHitTestVisible = false;
        // 上层材质提供雾色和颗粒，下层 BackdropEffect 提供页面实色的模糊采样。
        OpacityMask = new ImmutableSolidColorBrush(Colors.White, 0.84);
        ActualThemeVariantChanged += (_, _) => UpdateMaterial();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UpdateMaterial();
        base.OnAttachedToVisualTree(e);
    }

    private void UpdateMaterial()
    {
        // 弹层脱树时保留上一次有效材质，重新挂载时再按当前主题取值。
        if (this.TryFindResource("InAppAcrylicMaterial", ActualThemeVariant, out var value)
            && value is ExperimentalAcrylicMaterial material)
            Material = material;
    }
}
