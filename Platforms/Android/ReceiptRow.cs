using AndroidView = Android.Views.View;

namespace CaupoMobile.Controls;

public sealed class ReceiptRow : Grid
{
    public event EventHandler? RowTapped;
    public event EventHandler? RowLongPressed;

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();

        if (Handler?.PlatformView is not AndroidView view)
            return;

        view.Clickable = true;
        view.LongClickable = true;
        view.Click += Native_Click;
        view.LongClick += Native_LongClick;
    }

    protected override void OnHandlerChanging(HandlerChangingEventArgs args)
    {
        if (args.OldHandler?.PlatformView is AndroidView view)
        {
            view.Click -= Native_Click;
            view.LongClick -= Native_LongClick;
        }

        base.OnHandlerChanging(args);
    }

    private void Native_Click(object? sender, EventArgs e) => RowTapped?.Invoke(this, EventArgs.Empty);

    private void Native_LongClick(object? sender, AndroidView.LongClickEventArgs e)
    {
        e.Handled = true;
        RowLongPressed?.Invoke(this, EventArgs.Empty);
    }
}