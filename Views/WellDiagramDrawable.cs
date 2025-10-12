using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;
using Microsoft.Maui.Graphics;

namespace JoshWellControl.Views
{
    /// <summary>
    /// Well diagram (Annulus | String | Annulus)
    /// - Vertical scale is locked to a fixed TD TVD (no shrinking).
    /// - String stops at the bit line.
    /// - Mud/pocket segments are colored by density (darker = heavier).
    /// </summary>
    public sealed class WellDiagramDrawable : IDrawable
    {
        // ---- inbound data ---------------------------------------------------

        public TripStep? Step { get; private set; }
        public void SetStep(TripStep? step)
        {
            Step = step;

            // Cache TD once if caller didn't set FixedTdTvd_m.
            if (_cachedTdTvd_m <= 0 && step != null)
            {
                // Prefer a TD TVD provided by your sim; otherwise, fall back to:
                // max of bit TVD vs deepest pocket layer TVD seen so far.
                _cachedTdTvd_m =
                    step.BottomTVD_m > 0 ? step.BottomTVD_m
                  : Math.Max(step.BitTVD_m, step.LayersPocket?.Max(l => l.BottomTVD) ?? step.BitTVD_m);
            }
        }

        /// <summary>
        /// Set this once from your page (preferred: TVD at well TD).
        /// If left 0, the drawable uses the first Step to cache a TD.
        /// </summary>
        public double FixedTdTvd_m { get; set; } = 0;

        // ---- palette --------------------------------------------------------

        static readonly Color FrameColor   = new(0.10f, 0.10f, 0.12f, 1f);
        static readonly Color TubeOutline  = new(0.16f, 0.16f, 0.18f, 1f);
        static readonly Color BitLineColor = new(1.00f, 0.35f, 0.10f, 1f);
        static readonly Color LabelColor   = new(0.88f, 0.88f, 0.90f, 1f);
        static readonly Color LegendText   = new(0.78f, 0.78f, 0.82f, 0.90f);

        static readonly Color MudLight     = new(0.82f, 0.93f, 1.00f, 1f); // very light cyan
        static readonly Color MudDark      = new(0.02f, 0.12f, 0.28f, 1f); // deep navy
        static readonly Color PocketLight  = new(0.90f, 0.78f, 1.00f, 1f); // light lavender
        static readonly Color PocketDark   = new(0.28f, 0.00f, 0.38f, 1f); // dark purple
        static readonly Color Steel        = new(0.05f, 0.15f, 0.22f, 0.55f);

        static Color Lerp(Color a, Color b, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return new(
                (float)(a.Red   + (b.Red   - a.Red  ) * t),
                (float)(a.Green + (b.Green - a.Green) * t),
                (float)(a.Blue  + (b.Blue  - a.Blue ) * t),
                (float)(a.Alpha + (b.Alpha - a.Alpha) * t)
            );
        }

        static Color MudColor(double rho, double min, double max)    => Lerp(MudLight,    MudDark,    Normalize(rho, 0, 2200));
        static Color PocketColor(double rho, double min, double max) => Lerp(PocketLight, PocketDark, Normalize(rho, min, max));

        static double Normalize(double v, double min, double max)
        {
            if (max <= min) return 0.0;
            var t = (v - min) / (max - min);
            return Math.Clamp(t, 0.0, 1.0);
        }

        // ---- layout ---------------------------------------------------------

        const float Pad = 16f;
        const float LegendBox = 14f;

        record Columns(float AnnL, float StrL, float AnnR, float Width, float FullWidth);

        static Columns LayoutColumns(RectF r)
        {
            // three columns with a thin gap between them
            float gap = Math.Max(6f, r.Width * 0.02f);
            float colW = (r.Width - 2 * gap) / 3f;
            float x0 = r.X;
            return new Columns(
                AnnL: x0,
                StrL: x0 + colW + gap,
                AnnR: x0 + 2 * colW + 2 * gap,
                Width: colW,
                FullWidth: r.Width - 2
            );
        }

        static Func<double, float> MakeYMap(double tdTvd, RectF plot)
        {
            // 0 TVD at top; TD at bottom
            float yTop = plot.Top + 6f;
            float yBot = plot.Bottom - 6f;
            return tvd =>
            {
                double t = tdTvd > 0 ? tvd / tdTvd : 0.0;
                t = Math.Clamp(t, 0.0, 1.0);
                return (float)(yTop + (yBot - yTop) * t);
            };
        }

        // Draw stacked rectangles from TVD ranges
        static void DrawStackSegments(
            ICanvas c,
            float x,
            float w,
            IEnumerable<LayerRow> layers,
            Func<double, float> yOf,
            Func<double, double, double, Color> colorForRho,
            double rhoMin,
            double rhoMax)
        {
            foreach (var L in layers)
            {
                float yTop = yOf(L.TopTVD);
                float yBot = yOf(L.BottomTVD);
                if (yBot <= yTop + 0.5f) continue;

                c.FillColor = colorForRho(L.Rho_kgpm3, rhoMin, rhoMax);
                c.FillRectangle(x, yTop, w, yBot - yTop);
            }
        }

        // Draw pocket as one vertical gradient rectangle using layer colors as stops
        static void DrawPocketGradient(
            ICanvas c,
            float x,
            float w,
            IEnumerable<LayerRow> layers,
            Func<double, float> yOf,
            double bitTvd,
            double tdTvd,
            Func<double, double, double, Color> colorForRho,
            double rhoMin,
            double rhoMax)
        {
            // Normalize offsets within [bitTvd .. tdTvd]
            double span = Math.Max(tdTvd - bitTvd, 1e-6);

            // Build gradient stops at each layer boundary
            var stops = new List<PaintGradientStop>();
            foreach (var L in layers.OrderBy(l => l.TopTVD))
            {
                double top = Math.Max(L.TopTVD, bitTvd);
                double bot = Math.Min(L.BottomTVD, tdTvd);
                if (bot <= top) continue;

                float offTop = (float)((top - bitTvd) / span);
                float offBot = (float)((bot - bitTvd) / span);
                var col = colorForRho(L.Rho_kgpm3, rhoMin, rhoMax);

                // Add a stop at top and bottom (same color within layer)
                stops.Add(new PaintGradientStop(offTop, col));
                stops.Add(new PaintGradientStop(offBot, col));
            }

            if (stops.Count == 0)
                return;

            // Ensure sorted and de-duplicated (important for some renderers)
            stops = stops
                .OrderBy(s => s.Offset)
                .GroupBy(s => Math.Round(s.Offset, 4))
                .Select(g => g.First())
                .ToList();

            // Gradient is vertical within the destination rectangle (relative 0..1)
            var paint = new LinearGradientPaint
            {
                StartPoint = new PointF(0, 0),
                EndPoint   = new PointF(0, 1)
            };
            paint.GradientStops = stops.ToArray();

            // Destination rectangle spans from bit line to TD
            float yTop = yOf(bitTvd);
            float yBot = yOf(tdTvd);
            var dest = new RectF(x, yTop, w, Math.Max(0, yBot - yTop));

            c.SaveState();
            c.SetFillPaint(paint, dest);
            c.FillRectangle(dest);
            c.RestoreState();
        }

        // ---- internal state -------------------------------------------------

        double _cachedTdTvd_m = 0;      // captured once from first step if FixedTdTvd_m == 0
        double _rhoMin = 1200, _rhoMax = 1800;

        // Draw only left & right edges of a tube (no top/bottom stroke)
        static void DrawTubeSides(ICanvas c, float x, float w, float yTop, float yBot, Color stroke, float strokeSize = 2f)
        {
            c.StrokeColor = stroke;
            c.StrokeSize  = strokeSize;
            // left
            c.DrawLine(x, yTop, x, yBot);
            // right
            c.DrawLine(x + w, yTop, x + w, yBot);
        }

        // ---- draw -----------------------------------------------------------

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.Antialias = true;
            canvas.FillColor = FrameColor;
            canvas.FillRectangle(dirtyRect);

            if (Step is null)
            {
                DrawCenteredText(canvas, dirtyRect, "No data");
                return;
            }

            var step = Step;
            IEnumerable<LayerRow> annSeq    = step.LayersAnnulus is null ? Enumerable.Empty<LayerRow>() : step.LayersAnnulus;
            IEnumerable<LayerRow> strSeq    = step.LayersString  is null ? Enumerable.Empty<LayerRow>() : step.LayersString;
            IEnumerable<LayerRow> pocketSeq = step.LayersPocket  is null ? Enumerable.Empty<LayerRow>() : step.LayersPocket;

            // FIXED vertical scale (no shrinking)
            double tdTvd = FixedTdTvd_m > 0 ? FixedTdTvd_m : _cachedTdTvd_m;
            if (tdTvd <= 0) { DrawCenteredText(canvas, dirtyRect, "TD = 0"); return; }

            // density range (for color)
            var rhos = new List<double>(64);
            if (step.LayersPocket  != null) rhos.AddRange(step.LayersPocket.Select(l => l.Rho_kgpm3));
            if (step.LayersAnnulus != null) rhos.AddRange(step.LayersAnnulus.Select(l => l.Rho_kgpm3));
            if (step.LayersString  != null) rhos.AddRange(step.LayersString.Select(l => l.Rho_kgpm3));
            if (rhos.Count == 0) rhos.Add(step.BaseMud_kgpm3);
            _rhoMin = Math.Max(800,  Math.Floor(rhos.Min() / 5) * 5);
            _rhoMax = Math.Min(2500, Math.Ceiling(rhos.Max() / 5) * 5);
            if (_rhoMax <= _rhoMin) _rhoMax = _rhoMin + 1;

            // main plot
            var plot = new RectF(
                x: dirtyRect.X + Pad,
                y: dirtyRect.Y + Pad + 24,             // space for top headings
                width: dirtyRect.Width - 2 * Pad,
                height: dirtyRect.Height - 2 * Pad - 44 // bottom room for TD & legend
            );

            var cols = LayoutColumns(plot);
            var yOf = MakeYMap(tdTvd, plot);
            float ySurf = yOf(0);
            float yBit  = yOf(step.BitTVD_m);
            
            // headings
            canvas.FontSize = 16;
            canvas.FontColor = LabelColor;
            DrawTopCentered(canvas, "Annulus", cols.AnnL, cols.Width, plot.Top - 18);
            DrawTopCentered(canvas, "String",  cols.StrL, cols.Width, plot.Top - 18);
            DrawTopCentered(canvas, "Annulus", cols.AnnR, cols.Width, plot.Top - 18);

            // annulus above bit (both sides); if no rows, fill with base mud so no gaps
            var annAbove = annSeq.Where(l => l.BottomTVD <= step.BitTVD_m).ToArray();
            if (annAbove.Length > 0)
            {
                DrawStackSegments(canvas, cols.AnnL, cols.Width, annAbove, yOf, MudColor, _rhoMin, _rhoMax);
                DrawStackSegments(canvas, cols.AnnR, cols.Width, annAbove, yOf, MudColor, _rhoMin, _rhoMax);
            }
            else
            {
                canvas.FillColor = MudColor(step.BaseMud_kgpm3, _rhoMin, _rhoMax);
                var h = Math.Max(0, yBit - ySurf);
                canvas.FillRectangle(cols.AnnL, ySurf, cols.Width, h);
                canvas.FillRectangle(cols.AnnR, ySurf, cols.Width, h);
            }

            // string mud above bit (or fallback to base mud)
            var strAbove = strSeq.Where(l => l.BottomTVD <= step.BitTVD_m);

            if (strAbove.Any())
                DrawStackSegments(canvas, cols.StrL, cols.Width, strAbove, yOf, MudColor, _rhoMin, _rhoMax);
            else
            {
                canvas.FillColor = MudColor(step.BaseMud_kgpm3, _rhoMin, _rhoMax);
                canvas.FillRectangle(cols.StrL, ySurf, cols.Width, Math.Max(0, yBit - ySurf));
            }

            // pocket below bit — mirror to both annulus panes and tint inside string near tip
            var pocketBelow = pocketSeq
                .Where(l => l.BottomTVD > step.BitTVD_m)
                .Select(l => new LayerRow
                {
                    TopTVD     = Math.Max(l.TopTVD, step.BitTVD_m),
                    BottomTVD  = l.BottomTVD,
                    Rho_kgpm3  = l.Rho_kgpm3
                });

            if (pocketBelow.Any())
            {
                // Paint one gradient per annulus pane; no borders; uses pocket palette
                DrawPocketGradient(canvas, cols.AnnL, cols.FullWidth, pocketBelow, yOf, step.BitTVD_m, tdTvd, MudColor, _rhoMin, _rhoMax);
            }

            // outlines drawn last so frames sit on top and string appears clipped at the bit.
            // We draw only the vertical sides to avoid a bottom border at yBit (which looked like a horizontal line).
            DrawTubeSides(canvas, cols.StrL, cols.Width, ySurf, yBit,  TubeOutline, 2f); // String (surface→bit)
            DrawTubeSides(canvas, cols.AnnL, cols.Width, ySurf, yBit,  TubeOutline, 2f); // Annulus L (surface→bit)
            DrawTubeSides(canvas, cols.AnnR, cols.Width, ySurf, yBit,  TubeOutline, 2f); // Annulus R (surface→bit)
        }

        // ---- small helpers --------------------------------------------------
        static void DrawCenteredText(ICanvas c, RectF r, string text)
        {
            c.FontSize = 16;
            c.FontColor = new Color(0.75f, 0.75f, 0.78f, 1f);
            c.DrawString(text, r, HorizontalAlignment.Center, VerticalAlignment.Center);
        }

        static void DrawTopCentered(ICanvas c, string text, float x, float w, float y)
        {
            c.DrawString(text, new RectF(x, y, w, 20), HorizontalAlignment.Center, VerticalAlignment.Center);
        }
    }
}