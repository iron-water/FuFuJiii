using Android.Content;
using Android.Graphics;
using Android.Views;
using Path = Android.Graphics.Path;

namespace FuFuJiii.Android;

internal sealed class Glyph : View
{
    private readonly Paint paint = new(PaintFlags.AntiAlias);
    private readonly string shape;

    public Glyph(Context context, string shape, Color color) : base(context)
    {
        this.shape = shape;
        paint.Color = color;
        paint.StrokeWidth = 1.75f;
        paint.StrokeCap = Paint.Cap.Round;
        paint.StrokeJoin = Paint.Join.Round;
        ImportantForAccessibility = ImportantForAccessibility.No;
    }

    public void SetColor(Color color)
    {
        paint.Color = color;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        var size = Math.Min(Width, Height);
        if (shape == "mark") size = (int)(size * 0.64f);
        var save = canvas.Save();
        canvas.Translate((Width - size) / 2f, (Height - size) / 2f);
        canvas.Scale(size / 24f, size / 24f);
        paint.SetStyle(Paint.Style.Stroke);
        switch (shape)
        {
            case "mark":
                DrawMark(canvas);
                break;
            case "chat":
                using (var path = new Path())
                {
                    path.MoveTo(8, 18);
                    path.LineTo(4, 21);
                    path.LineTo(4, 15.5f);
                    path.CubicTo(0.5f, 10.4f, 4.2f, 4, 12, 4);
                    path.CubicTo(17.1f, 4, 21, 7.1f, 21, 11.4f);
                    path.CubicTo(21, 15.7f, 17.1f, 19, 12, 19);
                    path.CubicTo(10.5f, 19, 9.2f, 18.7f, 8, 18);
                    path.Close();
                    canvas.DrawPath(path, paint);
                }
                break;
            case "draft":
                canvas.DrawRoundRect(5, 3, 19, 21, 3, 3, paint);
                canvas.DrawLine(8.5f, 9, 15.5f, 9, paint);
                canvas.DrawLine(8.5f, 13, 15.5f, 13, paint);
                canvas.DrawLine(8.5f, 17, 12, 17, paint);
                break;
            case "workspace":
                canvas.DrawRoundRect(4, 4, 10.5f, 10.5f, 2, 2, paint);
                canvas.DrawRoundRect(13.5f, 4, 20, 10.5f, 2, 2, paint);
                canvas.DrawRoundRect(4, 13.5f, 10.5f, 20, 2, 2, paint);
                canvas.DrawRoundRect(13.5f, 13.5f, 20, 20, 2, 2, paint);
                break;
            case "settings":
                canvas.DrawLine(3, 6, 8, 6, paint);
                canvas.DrawCircle(11, 6, 2.5f, paint);
                canvas.DrawLine(14, 6, 21, 6, paint);
                canvas.DrawLine(3, 12, 13, 12, paint);
                canvas.DrawCircle(16, 12, 2.5f, paint);
                canvas.DrawLine(19, 12, 21, 12, paint);
                canvas.DrawLine(3, 18, 5, 18, paint);
                canvas.DrawCircle(8, 18, 2.5f, paint);
                canvas.DrawLine(11, 18, 21, 18, paint);
                break;
        }
        canvas.RestoreToCount(save);
    }

    private void DrawMark(Canvas canvas)
    {
        using var path = new Path();
        path.MoveTo(3, 13);
        path.CubicTo(5.1f, 13, 6.1f, 11.3f, 7.3f, 9.1f);
        path.LineTo(10, 4.6f);
        path.CubicTo(10.7f, 3.3f, 12, 3.6f, 12.5f, 5);
        path.LineTo(15.4f, 16.5f);
        path.CubicTo(15.9f, 18.2f, 17.3f, 18.5f, 18.3f, 17.1f);
        path.CubicTo(19.6f, 15.1f, 20.1f, 13.1f, 21, 12);
        canvas.DrawPath(path, paint);
        paint.SetStyle(Paint.Style.Fill);
        canvas.DrawCircle(9, 19.5f, 1.45f, paint);
        canvas.DrawCircle(19.6f, 5.2f, 1.45f, paint);
    }
}
