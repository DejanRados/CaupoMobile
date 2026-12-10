using CaupoMobile.Models;

namespace CaupoMobile.Controls;

public sealed class NativeArticlesView : View
{
    public static readonly BindableProperty ItemsSourceProperty = BindableProperty.Create(
        nameof(ItemsSource), typeof(IReadOnlyList<Artikl>), typeof(NativeArticlesView), null);

    public static readonly BindableProperty IsLoadingProperty = BindableProperty.Create(
        nameof(IsLoading), typeof(bool), typeof(NativeArticlesView), false);

    public IReadOnlyList<Artikl>? ItemsSource
    {
        get => (IReadOnlyList<Artikl>?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public bool IsLoading
    {
        get => (bool)GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public event EventHandler<Artikl>? ArticleTapped;
    public event EventHandler<Artikl>? ArticleLongPressed;

    internal void RaiseArticleTapped(Artikl artikl)
    {
        ArticleTapped?.Invoke(this, artikl);
    }

    internal void RaiseArticleLongPressed(Artikl artikl)
    {
        ArticleLongPressed?.Invoke(this, artikl);
    }
}