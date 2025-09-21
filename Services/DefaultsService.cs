using System.Collections.ObjectModel;
using Microsoft.Maui.Storage;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.Services;

public sealed class DefaultsService
{
    private const string SeedFlag = "defaults.seeded.v1";

    public void ApplyIfEmpty(ProjectState state)
    {
        if (Preferences.Get(SeedFlag, false)) return;
        Apply(state);
        Preferences.Set(SeedFlag, true);
    }

    public void Apply(ProjectState state)
    {
        // DRILL STRING (0–5000 m, OD 101.6 mm, ID 80.3 mm)
        state.DrillString.Clear();
        state.DrillString.Add(new Models.Models.DrillStringSection
        {
            FromMD_m = 0,
            ToMD_m = 5100,
            Tubular = new Models.Models.Tubular
            {
                Name = "DP",
                OuterDiameter_mm = 114.3,
                InnerDiameter_mm = 99.5,
                Length_m = 5100
            }
        });

        // SURVEYS (heel at 2600 m; lateral TVD ≈ 2381.97 m)
        state.Surveys.Clear();
        state.Surveys.Add(new SurveyStation { Md_m = 0,    Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 0 });
        state.Surveys.Add(new SurveyStation { Md_m = 2000, Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 2000 });
        state.Surveys.Add(new SurveyStation { Md_m = 3415, Inc_deg = 90, Azi_deg = 0,  Tvd_m = 3223 });
        state.Surveys.Add(new SurveyStation { Md_m = 5100, Inc_deg = 90, Azi_deg = 0,  Tvd_m = 3223 });

        // ANNULUS (casing 0–620; open hole 620–5000)
        state.Annulus.Clear();
        state.Annulus.Add(new Models.Models.AnnulusSection { FromMD_m = 0,   ToMD_m = 620,  HoleOrCasingOD_mm = 161.7, Name = "Casing" });
        state.Annulus.Add(new Models.Models.AnnulusSection { FromMD_m = 620, ToMD_m = 5100, HoleOrCasingOD_mm = 159.0, Name = "Open Hole" });

        // WINDOW (pore/frac at lateral TVD)
        state.Window.Pore.Clear();
        state.Window.Frac.Clear();
        state.Window.Pore.Add(new Models.Models.GradientPoint { TVD_m = 3223, Gradient_kgpm3perm = 1500 });
        state.Window.Frac.Add(new Models.Models.GradientPoint { TVD_m = 3223, Gradient_kgpm3perm = 2000 });
        
        // TRIP SETTINGS
        state.Settings.StartMD_m     = 5000;
        state.Settings.EndMD_m       = 0;
        state.Settings.Step_m        = 2.0;
        state.Settings.InitialSABP_kPa = 0;
        state.Settings.CrackFloatsPressure_kPa = 1250;
        state.Settings.BaseMudDensity_kgpm3 = 1315;
        state.Settings.DesiredOverKillDensity_kgpm3 = 30;
        state.Settings.PorePressurePlusOverKill_kgpm3 = (state.Window.Pore.FirstOrDefault()?.Gradient_kgpm3perm ?? 0) + state.Settings.DesiredOverKillDensity_kgpm3;

        // TRIP PLAN defaults (slug & backfill)
        // SLUG
        state.Slug.PlaceAtMD_m    = 3415;
        state.Slug.PlaceAtTVD_m = state.Surveys.FirstOrDefault(x => Math.Abs(x.Md_m - state.Slug.PlaceAtMD_m) < 10)?.Tvd_m ?? state.Slug.PlaceAtTVD_m;
        state.Slug.TotalVolume_m3 = state.Slug.PlaceAtMD_m * state.DrillString.FirstOrDefault()?.Tubular.Capacity_m3perm ?? 0.0;

        state.Slug.MudWeightDiff_kgpm3 =
            state.Settings.PorePressurePlusOverKill_kgpm3 - state.Settings.BaseMudDensity_kgpm3;
        state.Slug.KillWellPressure_kPa = state.Slug.MudWeightDiff_kgpm3 * state.Slug.PlaceAtTVD_m * 0.00981;
        state.Slug.Density_kgpm3   = (state.Slug.KillWellPressure_kPa + state.Settings.CrackFloatsPressure_kPa) / state.Slug.PlaceAtTVD_m / 0.00981 +
                                     state.Settings.PorePressurePlusOverKill_kgpm3;
        
        // BACKFILL
        state.Backfill.FixedVolume_m3  = 0.0162;
        state.Backfill.BackfillDensity_kgpm3    = 1300;
        state.Backfill.SwitchToBaseAfterFixed = true;
    }
}