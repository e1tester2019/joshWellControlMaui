using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using Microsoft.Maui.Graphics;
using JoshWellControl.Models;

namespace JoshWellControl.Drawing
{
    public sealed class EcdMudCapDrawable : IDrawable
    {
        private readonly Func<ObservableCollection<EcdMudCapStep>> _stepsAccessor;
        public EcdMudCapDrawable(Func<ObservableCollection<EcdMudCapStep>> stepsAccessor)
            => _stepsAccessor = stepsAccessor;

        public void Invalidate()
        {
            // If you wire this from ViewModel, call GraphicsView.Invalidate(); here is placeholder
        }

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            var steps = _stepsAccessor();
            if (steps == null || steps.Count == 0) return;

            var last = steps[^1]; // draw latest state

            float margin = 12;
            float colGap = 8;
            float w = (dirtyRect.Width - margin * 2 - colGap) / 2f;
            float h = dirtyRect.Height - margin * 2;

            var rectAnn = new RectF(margin, margin, w, h);
            var rectStr = new RectF(margin + w + colGap, margin, w, h);

            // Determine total vertical scale by max TVD encountered among layers
            double maxTvd = 0;
            foreach (var L in last.LayersAnnulus) maxTvd = Math.Max(maxTvd, L.BottomTVD);
            foreach (var L in last.LayersString)  maxTvd = Math.Max(maxTvd, L.BottomTVD);

            if (maxTvd <= 1e-6) maxTvd = 1;

            DrawColumn(canvas, rectAnn, last.LayersAnnulus, maxTvd, isAnnulus:true);
            DrawColumn(canvas, rectStr, last.LayersString,  maxTvd, isAnnulus:false);

            // Headers
            canvas.FontSize = 14;
            canvas.DrawString("Annulus", rectAnn, HorizontalAlignment.Center, VerticalAlignment.Top);
            canvas.DrawString("String",  rectStr,  HorizontalAlignment.Center, VerticalAlignment.Top);
        }

        private void DrawColumn(ICanvas canvas, RectF box, List<LayerSnapshot> layers, double maxTvd, bool isAnnulus)
        {
            // Background
            canvas.StrokeColor = Colors.LightGray;
            canvas.StrokeSize = 1;
            canvas.DrawRectangle(box);

            // sort by TVD
            layers.Sort((a,b) => a.TopTVD.CompareTo(b.TopTVD));

            foreach (var L in layers)
            {
                float yTop = box.Y + (float)(L.TopTVD / maxTvd) * box.Height;
                float yBot = box.Y + (float)(L.BottomTVD / maxTvd) * box.Height;
                if (yBot <= yTop + 0.5f) continue;

                var r = new RectF(box.X+1, yTop, box.Width-2, Math.Max(1, yBot - yTop));
                canvas.FillColor = PickColor(L, isAnnulus);
                canvas.FillRectangle(r);
                canvas.StrokeColor = Colors.Black.WithAlpha(0.15f);
                canvas.DrawRectangle(r);
            }
        }

        private Color PickColor(LayerSnapshot L, bool isAnnulus)
        {
            // Heuristic coloring by density
            // Air
            if (L.Rho_kgpm3 < 50) return Color.FromArgb("#F4CCCC");
            // Active vs slug(s)
            // Treat annular slug as darker teal, balancing slug as blue, dry-pipe slug gray
            if (isAnnulus)
            {
                // Assume anything > base mud is slug → dark teal
                return Color.FromArgb("#134F5C");
            }
            else
            {
                // In string: if ρ close to annulus slug → balancing (blue); if > balancing → dry-pipe (gray)
                if (L.Rho_kgpm3 > 1500) return Color.FromArgb("#999999"); // dry-pipe slug (heavier)
                if (L.Rho_kgpm3 > 1300) return Color.FromArgb("#3D85C6"); // balancing slug
                return Color.FromArgb("#6AA84F"); // active mud / base
            }
        }
    }
}