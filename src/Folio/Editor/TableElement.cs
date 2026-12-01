using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using Folio.Visuals;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace Folio.Editor;

/// <summary>
/// Eine Markdown-Tabelle als echtes Raster. Verdeckt den ganzen Block (Kopf, Trennzeile, Zeilen), solange der Cursor
/// draußen ist – wie ein Diagramm. Ein Klick in eine Zelle setzt den Cursor genau dorthin und zeigt den Quelltext.
/// </summary>
public sealed class TableElement : VisualLineElement
{
    readonly FolioEditor _editor;

    public MdTable Table { get; }

    internal TableRun? Run { get; private set; }

    public TableElement(FolioEditor editor, MdTable table, int documentLength) : base(1, documentLength)
    {
        _editor = editor;
        Table = table;
    }

    public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context) =>
        Run = new TableRun(this, TextRunProperties, context.TextView);

    public override int GetNextCaretPosition(int visualColumn, System.Windows.Documents.LogicalDirection direction, CaretPositioningMode mode)
    {
        if (direction == System.Windows.Documents.LogicalDirection.Forward)
        {
            if (visualColumn < VisualColumn) return VisualColumn;
            if (visualColumn < VisualColumn + VisualLength) return VisualColumn + VisualLength;
            return -1;
        }
        if (visualColumn > VisualColumn + VisualLength) return VisualColumn + VisualLength;
        if (visualColumn > VisualColumn) return VisualColumn;
        return -1;
    }

    /// <summary>Abstand über und unter dem Raster innerhalb der Zeile.</summary>
    public const double Top = 8, Bottom = 12;

    internal sealed class TableRun : TextEmbeddedObject
    {
        readonly TableElement _el;
        readonly TextRunProperties _props;
        readonly TextView _view;
        TableLayout? _layout;

        public TableRun(TableElement el, TextRunProperties props, TextView view)
        {
            _el = el;
            _props = props;
            _view = view;
        }

        public TableLayout Layout => _layout ??= Prepare(_view.ActualWidth);

        TableLayout Prepare(double available)
        {
            double width = _view.ActualWidth > 0 ? _view.ActualWidth - 8 : available is > 0 and < 1e6 ? available : 600;
            return _layout = _el._editor.GetTableLayout(_el.Table, Math.Max(160, width - 2));
        }

        double Height => Top + Layout.Height + Bottom;

        public override LineBreakCondition BreakBefore => LineBreakCondition.BreakPossible;
        public override LineBreakCondition BreakAfter => LineBreakCondition.BreakPossible;
        public override bool HasFixedSize => true;
        public override CharacterBufferReference CharacterBufferReference => default;
        public override int Length => 1;
        public override TextRunProperties Properties => _props;

        public override TextEmbeddedObjectMetrics Format(double remainingParagraphWidth)
        {
            Prepare(remainingParagraphWidth);
            return new TextEmbeddedObjectMetrics(Layout.Width + 2, Height, Height);
        }

        public override Rect ComputeBoundingBox(bool rightToLeft, bool sideways) => new(0, -Height, Layout.Width + 2, Height);

        public override void Draw(DrawingContext dc, Point origin, bool rightToLeft, bool sideways)
        {
            var ed = _el._editor;
            double age = ed.TableAge(_el.Table.Hash);
            var at = new Point(Math.Round(origin.X) + 1, Math.Round(origin.Y - Height + Top));
            Layout.Draw(dc, at, ed, ed.HoverTableRow(_el.Table.FirstLine), age);
        }
    }
}

/// <summary>
/// Fertig vermessene Tabelle: Spaltenbreiten, Zeilenhöhen und die formatierten Zelltexte. Wird pro Inhalt, Breite,
/// Thema und Schriftgröße zwischengespeichert (<see cref="FolioEditor.GetTableLayout"/>).
/// </summary>
public sealed class TableLayout
{
    const double Radius = 8;

    readonly MdTable _table;
    readonly FormattedText[][] _texts;
    readonly Geometry?[][] _codeBacks;
    readonly double _padX, _padY;

    /// <summary>Linke Kante jeder Spalte plus rechte Kante der letzten (Länge Spalten + 1).</summary>
    public double[] ColX { get; }
    /// <summary>Obere Kante jeder Zeile plus untere Kante der letzten.</summary>
    public double[] RowY { get; }
    public double Width => ColX[^1];
    public double Height => RowY[^1];
    public MdTable Table => _table;

    public TableLayout(MdTable table, double maxWidth, FolioEditor ed, double pixelsPerDip)
    {
        _table = table;
        var t = ThemeManager.Current;
        double fs = ed.FontSize * 0.95;
        _padX = Math.Round(fs * 0.8);
        _padY = Math.Round(fs * 0.5);
        int cols = Math.Max(1, table.Columns), rows = table.Rows.Count;

        _texts = new FormattedText[rows][];
        _codeBacks = new Geometry?[rows][];
        var natural = new double[cols];
        var minimum = new double[cols];
        for (int r = 0; r < rows; r++)
        {
            var row = table.Rows[r];
            _texts[r] = new FormattedText[cols];
            _codeBacks[r] = new Geometry?[cols];
            for (int c = 0; c < cols; c++)
            {
                var cell = c < row.Cells.Count ? row.Cells[c] : new MdCell();
                var ft = Build(cell, row.Header, fs, t, ed, pixelsPerDip);
                _texts[r][c] = ft;
                natural[c] = Math.Max(natural[c], Math.Ceiling(ft.Width) + 2 * _padX);
                minimum[c] = Math.Max(minimum[c], Math.Min(LongestWord(cell.Text) * fs * 0.56, 200) + 2 * _padX);
            }
        }

        // Spaltenbreiten: passt alles in natürlicher Breite, bleibt die Tabelle schmal. Sonst bekommt jede Spalte
        // mindestens ihr längstes Wort und den Rest im Verhältnis dazu, wie viel sie gern mehr hätte.
        var widths = new double[cols];
        double sumNatural = 0, sumMin = 0;
        for (int c = 0; c < cols; c++)
        {
            natural[c] = Math.Max(natural[c], 2 * _padX + fs * 1.5);
            minimum[c] = Math.Min(Math.Max(minimum[c], 2 * _padX + fs * 1.5), natural[c]);
            sumNatural += natural[c];
            sumMin += minimum[c];
        }
        if (sumNatural <= maxWidth) Array.Copy(natural, widths, cols);
        else if (sumMin <= maxWidth)
        {
            double extra = maxWidth - sumMin, want = sumNatural - sumMin;
            for (int c = 0; c < cols; c++) widths[c] = minimum[c] + (want > 0 ? extra * (natural[c] - minimum[c]) / want : 0);
        }
        else
            for (int c = 0; c < cols; c++) widths[c] = Math.Max(2 * _padX + 8, maxWidth * minimum[c] / sumMin);

        ColX = new double[cols + 1];
        for (int c = 0; c < cols; c++) ColX[c + 1] = ColX[c] + Math.Floor(widths[c]);

        RowY = new double[rows + 1];
        for (int r = 0; r < rows; r++)
        {
            double h = 0;
            for (int c = 0; c < cols; c++)
            {
                var ft = _texts[r][c];
                ft.MaxTextWidth = Math.Max(1, ColX[c + 1] - ColX[c] - 2 * _padX);
                ft.TextAlignment = (c < table.Align.Count ? table.Align[c] : MdAlign.None) switch
                {
                    MdAlign.Center => TextAlignment.Center,
                    MdAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left,
                };
                h = Math.Max(h, ft.Height);
                _codeBacks[r][c] = CodeBackground(table.Rows[r], c, ft);
            }
            RowY[r + 1] = RowY[r] + Math.Ceiling(h + 2 * _padY);
        }
    }

    static int LongestWord(string s)
    {
        int best = 0, cur = 0;
        foreach (char ch in s)
        {
            if (char.IsWhiteSpace(ch)) { best = Math.Max(best, cur); cur = 0; }
            else cur++;
        }
        return Math.Max(best, cur);
    }

    /// <summary>Zellen in der Schrift des Fließtexts (statische Segoe UI, siehe <see cref="Typography.Body"/>).</summary>
    static FontFamily CellFont => Typography.Body;

    static FormattedText Build(MdCell cell, bool header, double fs, FolioTheme t, FolioEditor ed, double ppd)
    {
        var face = Typography.Face(CellFont, FontStyles.Normal, header ? FontWeights.SemiBold : FontWeights.Normal);
        var ft = new FormattedText(cell.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, fs,
            ed.Brush(header ? t.Heading : t.Text), ppd)
        {
            Trimming = TextTrimming.None,
        };
        foreach (var run in cell.Runs)
        {
            int s = run.Start, n = run.Length;
            if (s < 0 || n <= 0 || s + n > cell.Text.Length) continue;
            var st = run.Style;
            var family = (st & MdStyle.Code) != 0 ? Typography.Mono : CellFont;
            var weight = (st & MdStyle.Bold) != 0 ? FontWeights.Bold : header ? FontWeights.SemiBold : FontWeights.Normal;
            var style = (st & MdStyle.Italic) != 0 ? FontStyles.Italic : FontStyles.Normal;
            ft.SetFontTypeface(Typography.Face(family, style, weight), s, n);
            if ((st & MdStyle.Code) != 0)
            {
                ft.SetFontSize(fs * Typography.CodeScale, s, n);
                ft.SetForegroundBrush(ed.Brush(t.CodeText), s, n);
            }
            if ((st & MdStyle.Strike) != 0) ft.SetTextDecorations(TextDecorations.Strikethrough, s, n);
            if ((st & MdStyle.Muted) != 0) ft.SetForegroundBrush(ed.Brush(t.TextFaint), s, n);
        }
        foreach (var l in cell.Links)
        {
            if (l.Start < 0 || l.Length <= 0 || l.Start + l.Length > cell.Text.Length) continue;
            ft.SetForegroundBrush(ed.Brush(t.Accent), l.Start, l.Length);
            ft.SetTextDecorations(ed.LinkUnderline, l.Start, l.Length);
        }
        return ft;
    }

    /// <summary>Weiche Kapseln hinter `Code` in einer Zelle (relativ zur Textposition der Zelle).</summary>
    Geometry? CodeBackground(MdTableRow row, int col, FormattedText ft)
    {
        if (col >= row.Cells.Count) return null;
        GeometryGroup? group = null;
        foreach (var run in row.Cells[col].Runs)
        {
            if ((run.Style & MdStyle.Code) == 0) continue;
            var g = ft.BuildHighlightGeometry(new Point(0, 0), run.Start, run.Length);
            if (g == null) continue;
            group ??= new GeometryGroup();
            // je Textzeile ein Rechteck (bei Umbruch mehrere) – leicht vergrößert und abgerundet
            foreach (var fig in PathGeometry.CreateFromGeometry(g).Figures)
            {
                var b = new PathGeometry(new[] { fig }).Bounds;
                if (b.IsEmpty || b.Width < 1) continue;
                b.Inflate(3, 0);
                group.Children.Add(new RectangleGeometry(new Rect(b.X, b.Y + 1, b.Width, Math.Max(1, b.Height - 2)), 4, 4));
            }
        }
        group?.Freeze();
        return group;
    }

    /// <summary>Zeichnet das Raster mit der linken oberen Ecke bei <paramref name="at"/>.</summary>
    public void Draw(DrawingContext dc, Point at, FolioEditor ed, int hoverRow, double age)
    {
        var t = ThemeManager.Current;
        // Einblenden beim ersten Erscheinen: kurz und leise, Zeile für Zeile
        double fade = Math.Clamp(age / 0.22, 0, 1);
        bool fading = fade < 1;
        if (fading) dc.PushOpacity(1 - Math.Pow(1 - fade, 3));

        var outer = new Rect(at.X, at.Y, Width, Height);
        var clip = new RectangleGeometry(outer, Radius, Radius);
        dc.DrawRoundedRectangle(ed.Brush(t.Paper), null, outer, Radius, Radius);
        dc.PushClip(clip);

        int rows = _table.Rows.Count, cols = ColX.Length - 1;
        for (int r = 0; r < rows; r++)
        {
            var row = new Rect(at.X, at.Y + RowY[r], Width, RowY[r + 1] - RowY[r]);
            if (_table.Rows[r].Header) dc.DrawRectangle(ed.Brush(t.CodeBack), null, row);
            else if (r == hoverRow) dc.DrawRectangle(ed.Brush(t.Hover), null, row);
        }

        // Linien: zwischen den Zeilen fein, unter dem Kopf etwas kräftiger, Spalten nur angedeutet
        var thin = ed.Pen(t.Rule, 1);
        for (int r = 1; r < rows; r++)
        {
            double y = at.Y + RowY[r] - 0.5;
            bool underHeader = _table.Rows[r - 1].Header && !_table.Rows[r].Header;
            dc.DrawLine(underHeader ? ed.Pen(t.PaperBorder, 1) : thin, new Point(at.X, y), new Point(at.X + Width, y));
        }
        for (int c = 1; c < cols; c++)
        {
            double x = at.X + ColX[c] - 0.5;
            dc.DrawLine(thin, new Point(x, at.Y), new Point(x, at.Y + Height));
        }

        for (int r = 0; r < rows; r++)
        {
            double rowAge = fading ? Math.Clamp((age - r * 0.02) / 0.2, 0, 1) : 1;
            double dy = fading ? (1 - (1 - Math.Pow(1 - rowAge, 3))) * 4 : 0;
            for (int c = 0; c < cols; c++)
            {
                var p = new Point(at.X + ColX[c] + _padX, at.Y + RowY[r] + _padY + dy);
                if (_codeBacks[r][c] is { } g)
                {
                    dc.PushTransform(new TranslateTransform(p.X, p.Y));
                    dc.DrawGeometry(ed.Brush(_table.Rows[r].Header ? t.Paper : t.CodeBack), null, g);
                    dc.Pop();
                }
                dc.DrawText(_texts[r][c], p);
            }
        }
        dc.Pop(); // Clip
        dc.DrawRoundedRectangle(null, ed.Pen(t.PaperBorder, 1), new Rect(outer.X + 0.5, outer.Y + 0.5, outer.Width - 1, outer.Height - 1), Radius, Radius);
        if (fading) dc.Pop();
    }

    /// <summary>Zeile und Spalte an einem Punkt relativ zur linken oberen Ecke (sonst -1).</summary>
    public (int Row, int Col) HitTest(Point p)
    {
        if (p.X < 0 || p.Y < 0 || p.X >= Width || p.Y >= Height) return (-1, -1);
        int r = 0, c = 0;
        while (r < RowY.Length - 2 && p.Y >= RowY[r + 1]) r++;
        while (c < ColX.Length - 2 && p.X >= ColX[c + 1]) c++;
        return (r, c);
    }

    /// <summary>Link unter dem Punkt (relativ zur linken oberen Ecke)?</summary>
    public string? LinkAt(Point p)
    {
        var (r, c) = HitTest(p);
        if (r < 0 || c >= _table.Rows[r].Cells.Count) return null;
        var cell = _table.Rows[r].Cells[c];
        if (cell.Links.Count == 0) return null;
        var local = new Point(p.X - ColX[c] - _padX, p.Y - RowY[r] - _padY);
        foreach (var l in cell.Links)
        {
            var g = _texts[r][c].BuildHighlightGeometry(new Point(0, 0), l.Start, l.Length);
            if (g != null && g.FillContains(local)) return l.Url;
        }
        return null;
    }
}
