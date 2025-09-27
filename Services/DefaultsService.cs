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
            ToMD_m = 5289,
            Tubular = new Tubular
            {
                Name = "DP",
                OuterDiameter_mm = 103.354,
                InnerDiameter_mm = 78.985,
                Length_m = 5289
            }
        });

        // SURVEYS (heel at 2600 m; lateral TVD ≈ 2381.97 m)
        state.Surveys.Clear();
        state.Surveys.Add(new SurveyStation { Md_m = 0,    Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 0 });
        state.Surveys.Add(new SurveyStation { Md_m = 2579, Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 2579 });
        state.Surveys.Add(new SurveyStation { Md_m = 3090, Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 3090 });
        state.Surveys.Add(new SurveyStation { Md_m = 3423, Inc_deg = 57.45,  Azi_deg = 0,  Tvd_m = 3369.94 });
        state.Surveys.Add(new SurveyStation { Md_m = 3615, Inc_deg = 90, Azi_deg = 0,  Tvd_m = 3423.03 });
        state.Surveys.Add(new SurveyStation { Md_m = 5289, Inc_deg = 90, Azi_deg = 0,  Tvd_m = 2423.03 });

        // ANNULUS (casing 0–620; open hole 620–5000)
        state.Annulus.Clear();
        state.Annulus.Add(new AnnulusSection { FromMD_m = 0,   ToMD_m = 2579,  HoleOrCasingOD_mm = 161.7, Name = "Casing" });
        state.Annulus.Add(new AnnulusSection { FromMD_m = 2579, ToMD_m = 5289, HoleOrCasingOD_mm = 159, Name = "Open Hole" });

        // WINDOW (pore/frac at lateral TVD)
        state.Window.Pore = new GradientPoint { TVD_m = 3423.03, Gradient_kgpm3perm = 1475 };
        state.Window.Frac = new GradientPoint { TVD_m = 3423.03, Gradient_kgpm3perm = 2000 };
        
        // TRIP SETTINGS
        state.Settings.StartMD_m     = 5289;
        state.Settings.EndMD_m       = 0;
        state.Settings.Step_m        = 100;
        state.Settings.CrackFloatsPressure_kPa = 2100;
        state.Settings.BaseMudDensity_kgpm3 = 1330;
        state.Settings.DesiredOverKillDensity_kgpm3 = 20;
        
        //Swab Settings
        
        
    }

    public void Save(ProjectState state)
    {
        Console.WriteLine("Hey I'm trying to save");
    }
}