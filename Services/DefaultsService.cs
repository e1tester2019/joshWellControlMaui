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
    }

    public void Save(ProjectState state)
    {
        Console.WriteLine("Hey I'm trying to save");
    }
}