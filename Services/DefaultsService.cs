using System;
using System.Collections.ObjectModel;
using System.Linq;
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
        state.DrillString.Add(new DrillStringSection
        {
            FromMD_m = 0,
            ToMD_m = 5768,
            Tubular = new Tubular
            {
                Name = "DP",
                OuterDiameter_mm = 103.354,
                InnerDiameter_mm = 78.985,
                Length_m = 5768
            }
        });

        // SURVEYS (heel at 2600 m; lateral TVD ≈ 2381.97 m)
        state.Surveys.Clear();
        state.Surveys.Add(new SurveyStation { Md_m = 0,    Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 0 });
        state.Surveys.Add(new SurveyStation { Md_m = 2890, Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 2890 });
        state.Surveys.Add(new SurveyStation { Md_m = 3223, Inc_deg = 57.45,  Azi_deg = 0,  Tvd_m = 3169.94 });
        state.Surveys.Add(new SurveyStation { Md_m = 3415, Inc_deg = 90, Azi_deg = 0,  Tvd_m = 3223.03 });
        state.Surveys.Add(new SurveyStation { Md_m = 5768, Inc_deg = 90, Azi_deg = 0,  Tvd_m = 3223.03 });

        // ANNULUS (casing 0–620; open hole 620–5000)
        state.Annulus.Clear();
        state.Annulus.Add(new AnnulusSection { FromMD_m = 0,   ToMD_m = 2432,  HoleOrCasingOD_mm = 161.7, Name = "Casing" });
        state.Annulus.Add(new AnnulusSection { FromMD_m = 2432, ToMD_m = 5768, HoleOrCasingOD_mm = 160.5, Name = "Open Hole" });

        // WINDOW (pore/frac at lateral TVD)
        state.Window.Pore = new GradientPoint { TVD_m = 3223.03, Gradient_kgpm3perm = 1500 };
        state.Window.Frac = new GradientPoint { TVD_m = 3223.03, Gradient_kgpm3perm = 2000 };
        
        // TRIP SETTINGS
        state.Settings.StartMD_m     = 5768;
        state.Settings.EndMD_m       = 0;
        state.Settings.Step_m        = 100;
        state.Settings.CrackFloatsPressure_kPa = 2100;
        state.Settings.BaseMudDensity_kgpm3 = 1400;
        state.Settings.DesiredOverKillDensity_kgpm3 = 20;
        state.Settings.PorePressurePlusOverKill_kgpm3 = (state.Window.Pore?.Gradient_kgpm3perm ?? 0) + state.Settings.DesiredOverKillDensity_kgpm3;
        
        // TRIP PLAN defaults (slug & backfill)
        // SLUG
        state.Slug.PlaceAtMD_m    = 3223;
        state.Slug.PlaceAtTVD_m = state.Surveys.FirstOrDefault(x => Math.Abs(x.Md_m - state.Slug.PlaceAtMD_m) < 10)?.Tvd_m ?? state.Slug.PlaceAtTVD_m;
        var deepestSurveyTVD = state.Surveys.Max(x => x.Tvd_m);
        
        state.Slug.TotalVolume_m3 = state.Slug.PlaceAtMD_m * state.DrillString.FirstOrDefault()?.Tubular.Capacity_m3perm ?? 0.0;

        state.Slug.MudWeightDiff_kgpm3 =
            state.Settings.PorePressurePlusOverKill_kgpm3 - state.Settings.BaseMudDensity_kgpm3;
        
        state.Slug.KillWellPressure_kPa = state.Slug.MudWeightDiff_kgpm3 * deepestSurveyTVD * 0.00981;
        state.Slug.Density_kgpm3   = (state.Slug.KillWellPressure_kPa + state.Settings.CrackFloatsPressure_kPa) / state.Slug.PlaceAtTVD_m / 0.00981 +
                                     state.Settings.PorePressurePlusOverKill_kgpm3;
        state.Slug.PipeKillMudWeightDiff_kgpm3 =
            state.Slug.Density_kgpm3 - state.Settings.BaseMudDensity_kgpm3;

        var openHoleDiameter = state.Annulus.First(x => x.Name == "Open Hole").HoleOrCasingOD_mm;
        var openHoleCapacity = Math.Pow(openHoleDiameter, 2) * 0.0007854 / 1000;
        var openHoleHeight = state.Slug.TotalVolume_m3 / openHoleCapacity;
        state.Slug.KillPipePressure_kPa = openHoleHeight * state.Slug.PipeKillMudWeightDiff_kgpm3 * 0.00981;
        state.Slug.KillAnnularPressure_kPa = state.Slug.KillWellPressure_kPa - state.Slug.KillPipePressure_kPa;
        
        // BACKFILL
        state.Backfill.FixedVolume_m3  = state.DrillString.Sum(x =>
        {
            var displacement = x.Tubular.Displacement_m3perm;
            var length = x.Length_m;
            return length * displacement;
        });
        
        var casedHoleDiameter = state.Annulus.First(x => x.Name == "Casing").HoleOrCasingOD_mm;
        var casedHoleCapacity = Math.Pow(casedHoleDiameter, 2) * 0.0007854 / 1000;
        var casedHoleHeight = state.Backfill.FixedVolume_m3 / casedHoleCapacity;
        
        state.Backfill.BackfillDensity_kgpm3    = state.Slug.KillAnnularPressure_kPa / casedHoleHeight / 0.00981 + state.Settings.BaseMudDensity_kgpm3;
        state.Backfill.SwitchToBaseAfterFixed = true;
        
        state.Settings.InitialSABP_kPa = (state.Settings.PorePressurePlusOverKill_kgpm3 - state.Settings.BaseMudDensity_kgpm3) * deepestSurveyTVD * 0.00981;

    }

    public void Save(ProjectState state)
    {
        Console.WriteLine("Hey I'm trying to save");
    }
}