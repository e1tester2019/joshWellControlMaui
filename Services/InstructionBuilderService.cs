using JoshWellControl.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace JoshWellControl.Services;

public interface IInstructionBuilderService
{
	/// <summary>
	/// Generate human-readable backfill & SABP instructions.
	/// </summary>
	/// <param name="inputs">The trip inputs used for the run.</param>
	/// <param name="steps">Engine output (ordered deep→shallow BitMD).</param>
	/// <param name="window">Pore/Frac window (for warnings at shoe).</param>
	/// <param name="standLength_m">Stand length; default 27 m (~90 ft).</param>
	/// <param name="recommendedSABP_kPa">
	/// Optional SABP hold target (e.g., from SwabEstimator). If null, uses steps' SABP average.
	/// </param>
	string Build(Models.Models.TripInputs inputs,
		IReadOnlyList<Models.Models.TripStep> steps,
		Models.Models.PressureWindow window,
		double standLength_m = 27.0,
		double? recommendedSABP_kPa = null);

	/// <summary>
	/// Structured rows (good for grids or export).
	/// </summary>
	IReadOnlyList<InstructionRow> BuildRows(Models.Models.TripInputs inputs,
		IReadOnlyList<Models.Models.TripStep> steps,
		Models.Models.PressureWindow window,
		double standLength_m = 27.0,
		double? recommendedSABP_kPa = null);
}

public sealed class InstructionRow
{
	public int StandNo { get; init; }
	public double FromMD_m { get; init; }
	public double ToMD_m { get; init; }
	public double Backfill_m3 { get; init; }
	public double Backfill_bbl { get; init; }
	public double HoldSABP_kPa { get; init; }
	public string Notes { get; set; } = "";
}
public sealed class InstructionBuilderService : IInstructionBuilderService
{
    // 1 m3 = 6.2898 bbl (US)
    private const double M3_TO_BBL = 6.28981077;

    public string Build(Models.Models.TripInputs inputs,
                        IReadOnlyList<Models.Models.TripStep> steps,
                        Models.Models.PressureWindow window,
                        double standLength_m = 27.0,
                        double? recommendedSABP_kPa = null)
    {
        var rows = BuildRows(inputs, steps, window, standLength_m, recommendedSABP_kPa);
        return RenderText(inputs, rows, steps, window, standLength_m, recommendedSABP_kPa);
    }

    public IReadOnlyList<InstructionRow> BuildRows(Models.Models.TripInputs inputs,
                                                   IReadOnlyList<Models.Models.TripStep> steps,
                                                   Models.Models.PressureWindow window,
                                                   double standLength_m = 27.0,
                                                   double? recommendedSABP_kPa = null)
    {
        if (steps == null || steps.Count == 0) return Array.Empty<InstructionRow>();

        // Steps are deep→shallow. We’ll aggregate into stand-sized bins by MD.
        double mdStart = inputs.Settings.StartMD_m;
        double mdEnd   = inputs.Settings.EndMD_m;
        if (mdEnd > mdStart) (mdStart, mdEnd) = (mdEnd, mdStart); // ensure mdStart is deeper

        int standCount = (int)Math.Ceiling((mdStart - mdEnd) / standLength_m);
        var rows = new List<InstructionRow>(standCount);

        // Precompute SABP to use (either from Swab or average from steps)
        double sabpTarget = recommendedSABP_kPa ?? Math.Max(1.0, steps.Average(s => s.SABP_kPa));

        // For backfill per-stand, use BackfillRemaining deltas across steps in that stand window.
        // Also detect the stand where fixed backfill crossed zero.
        double prevBackfillLeft = steps[0].BackfillRemaining_m3;
        int currentStand = 1;
        double standFrom = mdStart;
        double standTo = Math.Max(mdEnd, mdStart - standLength_m);

        int i = 0;
        while (currentStand <= standCount)
        {
            double standBackfill_m3 = 0.0;
            string notes = "";

            while (i < steps.Count && steps[i].BitMD_m <= standFrom + 1e-9 && steps[i].BitMD_m >= standTo - 1e-9)
            {
                double left = steps[i].BackfillRemaining_m3;
                double used = Math.Max(0.0, prevBackfillLeft - left);
                standBackfill_m3 += used;

                // Shoe frac margin check
                string warn = ShoeWarning(steps[i], window);
                if (!string.IsNullOrEmpty(warn))
                {
                    if (notes.Length > 0) notes += " | ";
                    notes += warn;
                }

                // Slug motion note (heuristic): if slug top or bottom moved across this stand range
                if (!double.IsNaN(steps[i].SlugBottomMD_m))
                {
                    if (steps[i].SlugBottomMD_m >= standTo && steps[i].SlugBottomMD_m <= standFrom)
                    {
                        notes = Append(notes, "Slug at bit vicinity; watch pressure peak.");
                    }
                }

                prevBackfillLeft = left;
                i++;
            }

            rows.Add(new InstructionRow
            {
                StandNo = currentStand,
                FromMD_m = standFrom,
                ToMD_m = standTo,
                Backfill_m3 = standBackfill_m3,
                Backfill_bbl = standBackfill_m3 * M3_TO_BBL,
                HoldSABP_kPa = sabpTarget,
                Notes = notes
            });

            currentStand++;
            standFrom = standTo;
            standTo = Math.Max(mdEnd, standFrom - standLength_m);
        }

        // Mark the stand where fixed backfill was exhausted
        MarkBackfillSwitch(rows, steps);

        return rows;
    }

    // ----- helpers -----

    private static string RenderText(Models.Models.TripInputs inputs,
                                     IReadOnlyList<InstructionRow> rows,
                                     IReadOnlyList<Models.Models.TripStep> steps,
                                     Models.Models.PressureWindow window,
                                     double standLength_m,
                                     double? sabpTarget_kPa)
    {
        var sb = new StringBuilder();

        // Header
        sb.AppendLine("TRIP INSTRUCTIONS — Slug & Backfill (Numerical Model)");
        sb.AppendLine($"Start MD: {inputs.Settings.StartMD_m:F1} m → End MD: {inputs.Settings.EndMD_m:F1} m | Step: {inputs.Settings.Step_m:F1} m");
        sb.AppendLine($"Base Mud: ρ={inputs.Settings.BaseMudDensity_kgpm3:F0} kg/m³ | Slug: ρ={inputs.Slug.Density_kgpm3:F0} kg/m³, V={inputs.Slug.TotalVolume_m3:F2} m³");
        sb.AppendLine($"Backfill (fixed): V={inputs.Backfill.FixedVolume_m3:F2} m³ @ ρ={inputs.Backfill.BackfillDensity_kgpm3:F0} kg/m³ | Then base mud: {(inputs.Backfill.SwitchToBaseAfterFixed ? "YES" : "NO")}");
        sb.AppendLine($"Stand length: {standLength_m:F1} m | SABP target: {(sabpTarget_kPa.HasValue ? sabpTarget_kPa.Value.ToString("F0") : "—")} kPa");
        sb.AppendLine(new string('-', 72));

        // Table header
        sb.AppendLine($"{"#",-3} {"From MD(m)",-12} {"To MD(m)",-10} {"Backfill (m³)",-14} {"Backfill (bbl)",-15} {"Hold SABP (kPa)",-16} Notes");
        sb.AppendLine(new string('-', 72));

        foreach (var r in rows)
        {
            sb.AppendLine(
                $"{r.StandNo,-3} {r.FromMD_m, -12:F1} {r.ToMD_m, -10:F1} {r.Backfill_m3, -14:F2} {r.Backfill_bbl, -15:F2} {r.HoldSABP_kPa, -16:F0} {r.Notes}");
        }

        // Footer: key warnings & guidance
        sb.AppendLine(new string('-', 72));
        sb.AppendLine("GUIDANCE:");
        sb.AppendLine("• Maintain well full: pump the listed backfill each stand from surface.");
        sb.AppendLine("• Hold SABP at or above target while hoisting; increase if swab spikes are observed.");
        sb.AppendLine("• If 'Shoe margin low' appears, slow hoist and/or reduce SABP to stay below frac at the shoe.");
        sb.AppendLine("• If losses occur, consider LCM placement across the loss zone before circulating pill to surface.");
        return sb.ToString();
    }

    private static string Append(string notes, string addon)
        => string.IsNullOrEmpty(notes) ? addon : $"{notes}; {addon}";

    private static void MarkBackfillSwitch(List<InstructionRow> rows, IReadOnlyList<Models.Models.TripStep> steps)
    {
        if (steps.Count == 0) return;

        // Find first index where BackfillRemaining <= ~0
        int idx = -1;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].BackfillRemaining_m3 <= 1e-6)
            {
                idx = i; break;
            }
        }
        if (idx < 0) return;

        // Find stand covering that step BitMD
        double md = steps[idx].BitMD_m;
        foreach (var r in rows)
        {
            if (md <= r.FromMD_m + 1e-9 && md >= r.ToMD_m - 1e-9)
            {
                r.Notes = Append(r.Notes, "Fixed backfill exhausted → switch to base mud.");
                break;
            }
        }
    }

    private static string ShoeWarning(Models.Models.TripStep step, Models.Models.PressureWindow window)
    {
        // We compare ESD at shoe vs frac gradient curve.
        // Assumption: PressureWindow.GradientPoint.Gradient_kgpm3perm is an Equivalent Static Density
        // per meter representation (effectively kg/m³). If your window stores kPa/m, convert to ESD.
        double esdShoe = step.ESDatShoe_kgpm3;

        double fracAllowed = InterpESD(window.Frac, step.BitTVD_m /* use bit TVD as proxy; better: shoe TVD if you supply it */);
        double poreESD = InterpESD(window.Pore, step.BitTVD_m);

        if (fracAllowed <= 0) return "";
        double margin = fracAllowed - esdShoe;

        if (margin < 0)
            return "WARNING: Shoe over frac! Reduce SABP / backfill weight immediately.";
        if (margin < 50) // ~50 kg/m³ ~ 0.2 ppg; tune threshold as you like
            return "Caution: Shoe margin low.";

        // Optional: caution if close to pore too (not typical here since ESD @ shoe high is the risk)
        return "";
    }

    private static double InterpESD(IList<Models.Models.GradientPoint> pts, double tvd_m)
    {
        if (pts == null || pts.Count == 0) return 0;
        // ensure sorted by TVD
        var arr = pts.OrderBy(p => p.TVD_m).ToArray();
        if (tvd_m <= arr[0].TVD_m) return arr[0].Gradient_kgpm3perm;
        if (tvd_m >= arr[^1].TVD_m) return arr[^1].Gradient_kgpm3perm;

        int lo = 0, hi = arr.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (arr[mid].TVD_m <= tvd_m) lo = mid; else hi = mid;
        }
        double t = (tvd_m - arr[lo].TVD_m) / (arr[hi].TVD_m - arr[lo].TVD_m);
        return arr[lo].Gradient_kgpm3perm + t * (arr[hi].Gradient_kgpm3perm - arr[lo].Gradient_kgpm3perm);
    }
}