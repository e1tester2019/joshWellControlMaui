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

        static readonly Color MudLight     = new(0.10f, 0.65f, 0.85f, 1f);
        static readonly Color MudDark      = new(0.05f, 0.30f, 0.55f, 1f);
        static readonly Color PocketLight  = new(0.35f, 0.30f, 0.60f, 1f);
        static readonly Color PocketDark   = new(0.20f, 0.15f, 0.35f, 1f);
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

        static Color MudColor(double rho, double min, double max)    => Lerp(MudLight,    MudDark,    Normalize(rho, min, max));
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

        record Columns(float AnnL, float StrL, float AnnR, float Width);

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
                Width: colW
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

        // ---- internal state -------------------------------------------------

        double _cachedTdTvd_m = 0;      // captured once from first step if FixedTdTvd_m == 0
        double _rhoMin = 1200, _rhoMax = 1800;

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

            // frames
            canvas.StrokeColor = TubeOutline;
            canvas.StrokeSize = 2f;
            void Tube(float x) => canvas.DrawRectangle(x, plot.Top, cols.Width, plot.Height);
            Tube(cols.AnnL); Tube(cols.StrL); Tube(cols.AnnR);

            // headings
            canvas.FontSize = 16;
            canvas.FontColor = LabelColor;
            DrawTopCentered(canvas, "Annulus", cols.AnnL, cols.Width, plot.Top - 18);
            DrawTopCentered(canvas, "String",  cols.StrL, cols.Width, plot.Top - 18);
            DrawTopCentered(canvas, "Annulus", cols.AnnR, cols.Width, plot.Top - 18);

            // annulus above bit (both sides)
            var annAbove = annSeq.Where(l => l.BottomTVD <= step.BitTVD_m);
            DrawStackSegments(canvas, cols.AnnL, cols.Width, annAbove, yOf, MudColor, _rhoMin, _rhoMax);
            DrawStackSegments(canvas, cols.AnnR, cols.Width, annAbove, yOf, MudColor, _rhoMin, _rhoMax);

            // string mud above bit (or fallback to base mud)
            var strAbove = strSeq.Where(l => l.BottomTVD <= step.BitTVD_m);

            float ySurf = yOf(0);
            float yBit  = yOf(step.BitTVD_m);

            if (strAbove.Any())
                DrawStackSegments(canvas, cols.StrL, cols.Width, strAbove, yOf, MudColor, _rhoMin, _rhoMax);
            else
            {
                canvas.FillColor = MudColor(step.BaseMud_kgpm3, _rhoMin, _rhoMax);
                canvas.FillRectangle(cols.StrL, ySurf, cols.Width, Math.Max(0, yBit - ySurf));
            }

            // steel overlay (surface → bit), centered inside the string tube
            canvas.FillColor = Steel;
            var steelX = cols.StrL + cols.Width * 0.18f;
            var steelW = cols.Width * 0.64f;
            canvas.FillRectangle(steelX, ySurf, steelW, Math.Max(0, yBit - ySurf));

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
                DrawStackSegments(canvas, cols.AnnL, cols.Width, pocketBelow, yOf, PocketColor, _rhoMin, _rhoMax);
                DrawStackSegments(canvas, cols.AnnR, cols.Width, pocketBelow, yOf, PocketColor, _rhoMin, _rhoMax);
                // subtle hint inside string (not full width)
                DrawStackSegments(canvas, cols.StrL + cols.Width * 0.10f, cols.Width * 0.80f,
                                  pocketBelow, yOf, PocketColor, _rhoMin, _rhoMax);
            }

            // bit line
            canvas.StrokeColor = BitLineColor;
            canvas.StrokeSize = 2.5f;
            canvas.DrawLine(plot.Left, yBit, plot.Right, yBit);
            canvas.FontColor = BitLineColor;
            canvas.FontSize = 12;
            canvas.DrawString("Bit", plot.Right - 40, yBit - 2, HorizontalAlignment.Right);

            // TD line (fixed)
            float yTD = yOf(tdTvd);
            canvas.DrawLine(plot.Left, yTD, plot.Right, yTD);
            canvas.DrawString($"TD {tdTvd:F0} m", plot.Right - 4, yTD + 2, HorizontalAlignment.Right);

            // legend + backfill
            DrawLegend(canvas, new RectF(cols.AnnR, plot.Top + 8, cols.Width, 50));
            canvas.FontColor = LabelColor;
            canvas.FontSize = 18;
            canvas.DrawString($"Backfill remaining   {step.BackfillRemaining_m3:F3} m³",
                               plot.Left, dirtyRect.Top + 6, HorizontalAlignment.Left);
        }

        // ---- small helpers --------------------------------------------------

        static void DrawLegend(ICanvas c, RectF box)
        {
            c.FontColor = LegendText;
            c.FontSize = 12;

            // pocket swatch
            c.FillColor = Lerp(PocketLight, PocketDark, 0.4);
            c.FillRectangle(box.Left, box.Top, LegendBox, LegendBox);
            c.DrawString("Pocket", box.Left + LegendBox + 8, box.Top + 2, HorizontalAlignment.Left);

            // mud swatch
            c.FillColor = Lerp(MudLight, MudDark, 0.4);
            c.FillRectangle(box.Left, box.Top + LegendBox + 6, LegendBox, LegendBox);
            c.DrawString("Mud (ρ↑ → darker)", box.Left + LegendBox + 8, box.Top + LegendBox + 8, HorizontalAlignment.Left);
        }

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