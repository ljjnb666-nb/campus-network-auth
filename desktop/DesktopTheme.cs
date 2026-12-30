using System.Drawing;

internal enum ButtonKind { Primary, Normal, Inline, Danger, DangerFilled }

internal static class DesktopTheme
{
    private static bool dark;
    internal static event System.Action Changed;
    internal static bool Dark
    {
        get { return dark; }
        set
        {
            if (dark==value) return;
            dark=value;
            var changed=Changed;
            if (changed!=null) changed();
        }
    }
    internal static Color Ink { get { return Dark ? Color.FromArgb(227,234,248) : Color.FromArgb(23,30,54); } }
    internal static Color Secondary { get { return Dark ? Color.FromArgb(184,199,222) : Color.FromArgb(79,93,119); } }
    internal static Color Navigation { get { return Dark ? Color.FromArgb(28,38,59) : Color.FromArgb(218,224,255); } }
    internal static Color Upload { get { return Dark ? Color.FromArgb(202,161,255) : Color.FromArgb(116,55,211); } }
    internal static Color AccentSurface { get { return Dark ? Color.FromArgb(39,54,82) : Color.FromArgb(237,244,255); } }
    internal static Color FormBgColor { get { return Dark ? Color.FromArgb(21,26,37) : Color.FromArgb(247,248,255); } }
    internal static Color CardBgColor { get { return Dark ? Color.FromArgb(32,39,54) : Color.White; } }
    internal static Color Divider { get { return Dark ? Color.FromArgb(65,79,103) : Color.FromArgb(226,232,240); } }
    internal static readonly Color ToneInfo = Color.FromArgb(100, 116, 139);
    internal static readonly Color ToneBusy = Color.FromArgb(30, 96, 213);
    internal static readonly Color ToneOk = Color.FromArgb(22, 163, 74);
    internal static readonly Color ToneWarn = Color.FromArgb(217, 119, 6);
    internal static readonly Color ToneFail = Color.FromArgb(220, 38, 38);

    internal static Color StatusInk(Color tone)
    {
        if (!Dark)
        {
            if (tone == ToneBusy) return Color.FromArgb(24,87,199);
            if (tone == ToneOk) return Color.FromArgb(12,112,55);
            if (tone == ToneWarn) return Color.FromArgb(146,76,0);
            if (tone == ToneFail) return Color.FromArgb(181,28,38);
            if (tone == ToneInfo) return Secondary;
            return tone;
        }
        if (tone == ToneBusy) return Color.FromArgb(138,186,255);
        if (tone == ToneOk) return Color.FromArgb(90,214,149);
        if (tone == ToneWarn) return Color.FromArgb(255,196,101);
        if (tone == ToneFail) return Color.FromArgb(255,144,144);
        if (tone == ToneInfo) return Color.FromArgb(183,199,222);
        return tone;
    }

    internal struct ButtonColors
    {
        internal readonly Color Background, Border, Text;
        internal readonly bool DrawBorder;

        internal ButtonColors(Color background, Color border, Color text, bool drawBorder)
        {
            Background = background;
            Border = border;
            Text = text;
            DrawBorder = drawBorder;
        }
    }

    internal static ButtonColors Button(ButtonKind kind, bool enabled, bool isPressed,
        bool isHovered, bool focusCue, Color parentColor)
    {
        Color back, border, text;
        bool drawBorder = true;

        if (!enabled)
        {
            back = Color.FromArgb(243, 244, 246);
            border = Color.FromArgb(229, 231, 235);
            text = Color.FromArgb(156, 163, 175);
        }
        else
        {
            switch (kind)
            {
                case ButtonKind.Inline:
                    back = isPressed ? Color.FromArgb(220,233,255) :
                        isHovered || focusCue ? Color.FromArgb(235,242,255) : parentColor;
                    border = back;
                    drawBorder = false;
                    text = ToneBusy;
                    break;
                case ButtonKind.Primary:
                    back = isPressed ? Color.FromArgb(23, 78, 174) : (isHovered ? Color.FromArgb(43, 114, 238) : Color.FromArgb(55, 128, 251));
                    border = back;
                    drawBorder = false;
                    text = Color.White;
                    break;
                case ButtonKind.Danger:
                    back = isPressed ? Color.FromArgb(254, 202, 202) : (isHovered ? Color.FromArgb(254, 226, 226) : Color.FromArgb(255, 245, 245));
                    border = isHovered ? Color.FromArgb(248, 113, 113) : Color.FromArgb(252, 165, 165);
                    text = Color.FromArgb(220, 38, 38);
                    break;
                case ButtonKind.DangerFilled:
                    back = isPressed ? Color.FromArgb(185, 28, 28) : (isHovered ? Color.FromArgb(239, 68, 68) : Color.FromArgb(220, 38, 38));
                    border = back;
                    drawBorder = false;
                    text = Color.White;
                    break;
                default: // Normal
                    back = isPressed ? Color.FromArgb(229, 231, 235) : (isHovered ? Color.FromArgb(243, 244, 246) : Color.White);
                    border = isHovered ? Color.FromArgb(148, 163, 184) : Color.FromArgb(209, 213, 219);
                    text = Color.FromArgb(51, 65, 85);
                    break;
            }
        }

        if (Dark && enabled && kind == ButtonKind.Inline)
        {
            back = isPressed ? Color.FromArgb(51,72,106) : isHovered || focusCue ? AccentSurface : parentColor;
            text = StatusInk(ToneBusy);
        }
        else if (Dark && (!enabled || kind == ButtonKind.Normal || kind == ButtonKind.Danger))
        {
            back=enabled && isPressed ? AccentSurface : enabled && isHovered ? Color.FromArgb(64,79,102) : Color.FromArgb(46,58,78);
            border=Color.FromArgb(99,117,143);
            text=!enabled ? Color.Silver : kind==ButtonKind.Danger ? StatusInk(ToneFail) : Ink;
        }
        return new ButtonColors(back, border, text, drawBorder);
    }

    internal static Color StatusBackground(Color currentTone)
    {
        if (Dark)
        {
            if (currentTone == ToneOk) return Color.FromArgb(24,57,47);
            if (currentTone == ToneWarn) return Color.FromArgb(66,49,28);
            if (currentTone == ToneFail) return Color.FromArgb(69,36,46);
            return currentTone == ToneBusy ? AccentSurface : CardBgColor;
        }
        if (currentTone == ToneOk) return Color.FromArgb(240, 253, 244);
        if (currentTone == ToneBusy) return Color.FromArgb(239, 246, 255);
        if (currentTone == ToneWarn) return Color.FromArgb(255, 251, 235);
        if (currentTone == ToneFail) return Color.FromArgb(254, 242, 242);
        return Color.FromArgb(248, 250, 252);
    }

    internal static Color StatusBorder(Color currentTone)
    {
        if (Dark) return Color.FromArgb(120, StatusInk(currentTone));
        if (currentTone == ToneOk) return Color.FromArgb(187, 247, 208);
        if (currentTone == ToneBusy) return Color.FromArgb(191, 219, 254);
        if (currentTone == ToneWarn) return Color.FromArgb(253, 230, 138);
        if (currentTone == ToneFail) return Color.FromArgb(254, 202, 202);
        return Color.FromArgb(226, 232, 240);
    }
}
