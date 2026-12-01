using ALyricEase.Infrastructure;
using Avalonia;
using Avalonia.Controls;

namespace ALyricEase;

/// <summary>首次打开才创建弹窗，之后复用同一视图，焦点与进退场仍由弹窗自身处理。</summary>
public abstract class DeferredDialog : Decorator
{
    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<DeferredDialog, bool>(nameof(IsOpen));

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsOpenProperty) return;

        if (IsOpen && Child is null)
        {
            var view = CreateDialog();
            view.IsVisible = false;
            Child = view;
        }
        if (Child is { } dialog) ModalVisibilityTransition.SetIsOpen(dialog, IsOpen);
    }

    protected abstract Control CreateDialog();
}

public sealed class DeferredDialog<TDialog> : DeferredDialog where TDialog : Control, new()
{
    protected override Control CreateDialog() => new TDialog();
}
