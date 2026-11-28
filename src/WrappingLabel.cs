using System;
using System.Drawing;
using System.Windows.Forms;

// A label docked to the top or bottom that grows tall enough to show all its text wrapped at its width.
// (A docked AutoSize label doesn't wrap reliably, and on Mono not at all.)
sealed class WrappingLabel : Label
{
    public WrappingLabel()
    {
        AutoSize = false;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        FitHeight();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        FitHeight();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        FitHeight();
    }

    void FitHeight()
    {
        int width = Width - Padding.Horizontal;
        if (width <= 0)
            return;
        Size size = TextRenderer.MeasureText(Text ?? "", Font, new Size(width, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
        int height = Math.Max(Font.Height, size.Height) + Padding.Vertical;
        if (Height != height)
            Height = height;
    }
}
