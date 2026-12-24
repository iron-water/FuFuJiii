using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;

namespace FuFuJiii.Android;

internal sealed record FuFuJiiiPalette(
    Color Background,
    Color Surface,
    Color SurfaceElevated,
    Color AccentSoft,
    Color Ink,
    Color Muted,
    Color Mint,
    Color MintDark,
    Color DangerSoft,
    Color DangerText,
    Color Hairline)
{
    public static readonly FuFuJiiiPalette Dark = new(
        Color.ParseColor("#101311"),
        Color.ParseColor("#1A201C"),
        Color.ParseColor("#222A25"),
        Color.ParseColor("#293B31"),
        Color.ParseColor("#F2F5F1"),
        Color.ParseColor("#A6B3AB"),
        Color.ParseColor("#B7E8C5"),
        Color.ParseColor("#14271C"),
        Color.ParseColor("#3B2424"),
        Color.ParseColor("#F4B4B4"),
        Color.ParseColor("#2F3B34"));
}

internal sealed class UiKit(Context context)
{
    public Context Context => context;
    public FuFuJiiiPalette Colors => FuFuJiiiPalette.Dark;

    public int Dp(float value) => (int)MathF.Round(value * context.Resources!.DisplayMetrics!.Density);

    public GradientDrawable Pill(Color fill, float radiusDp = 18, Color? stroke = null)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(fill);
        drawable.SetCornerRadius(Dp(radiusDp));
        if (stroke is Color border)
            drawable.SetStroke(Math.Max(1, Dp(1)), border);
        return drawable;
    }

    public LinearLayout Column() => new(context) { Orientation = Orientation.Vertical };
    public LinearLayout Row() => new(context) { Orientation = Orientation.Horizontal };

    public LinearLayout Card(int padDp = 16, int bottomMarginDp = 12)
    {
        var card = Column();
        card.Background = Pill(Colors.Surface, 20, Colors.Hairline);
        var pad = Dp(padDp);
        card.SetPadding(pad, pad, pad, pad);
        card.LayoutParameters = new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(bottomMarginDp) };
        return card;
    }

    public TextView Label(string text, float sp = 14, Color? color = null, TypefaceStyle style = TypefaceStyle.Normal)
    {
        var view = new TextView(context) { Text = text };
        view.SetTextSize(ComplexUnitType.Sp, sp);
        view.SetTextColor(color ?? Colors.Ink);
        view.SetTypeface(Typeface.SansSerif, style);
        return view;
    }

    public TextView Badge(string text, bool active = false)
    {
        var view = Label(text, 11.5f, active ? Colors.Mint : Colors.Muted, TypefaceStyle.Bold);
        view.Background = Pill(active ? Colors.AccentSoft : Colors.SurfaceElevated, 99);
        view.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        return view;
    }

    public Button ActionButton(string text, bool primary = false, bool danger = false, EventHandler? onClick = null)
    {
        var button = new Button(context) { Text = text };
        button.SetAllCaps(false);
        button.SetTextSize(ComplexUnitType.Sp, 13.5f);
        button.SetTypeface(Typeface.SansSerif, TypefaceStyle.Bold);
        var fill = danger ? Colors.DangerSoft : primary ? Colors.Mint : Colors.AccentSoft;
        var fg = danger ? Colors.DangerText : primary ? Colors.MintDark : Colors.Ink;
        button.SetTextColor(fg);
        button.Background = Pill(fill, 99);
        button.SetPadding(Dp(14), Dp(8), Dp(14), Dp(8));
        button.SetMinimumHeight(Dp(38));
        button.SetMinHeight(Dp(38));
        button.SetMinimumWidth(0);
        button.SetMinWidth(0);
        if (onClick is not null)
            button.Click += onClick;
        return button;
    }

    public EditText InputBox(string hint, string initial = "", InputTypes inputType = InputTypes.ClassText)
    {
        var edit = new EditText(context)
        {
            Hint = hint,
            Text = initial,
            InputType = inputType,
        };
        edit.SetTextSize(ComplexUnitType.Sp, 14f);
        edit.SetTextColor(Colors.Ink);
        edit.SetHintTextColor(Colors.Muted);
        edit.Background = Pill(Colors.SurfaceElevated, 14, Colors.Hairline);
        edit.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        return edit;
    }

    public LinearLayout.LayoutParams FillWidth(int topDp = 0, int bottomDp = 0) =>
        new(-1, -2) { TopMargin = Dp(topDp), BottomMargin = Dp(bottomDp) };

    public LinearLayout.LayoutParams Wrap(int rightDp = 0, int topDp = 0) =>
        new(-2, -2) { RightMargin = Dp(rightDp), TopMargin = Dp(topDp) };
}
