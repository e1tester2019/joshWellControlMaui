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
            ToMD_m = 5243,
            Tubular = new Tubular
            {
                Name = "DP",
                OuterDiameter_mm = 103.354,
                InnerDiameter_mm = 78.985,
                Length_m = 5423
            }
        });

        // SURVEYS (heel at 2600 m; lateral TVD ≈ 2381.97 m)
        state.Surveys.Clear();
        state.Surveys.Add(new SurveyStation { Md_m = 0,    Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 0 });
        state.Surveys.Add(new SurveyStation { Md_m = 2009, Inc_deg = 0,  Azi_deg = 0,  Tvd_m = 2009 });
        state.Surveys.Add(new SurveyStation { Md_m = 2326, Inc_deg = 32,  Azi_deg = 61,  Tvd_m = 2302.75 });
        state.Surveys.Add(new SurveyStation { Md_m = 2874, Inc_deg = 46,  Azi_deg = 168,  Tvd_m = 2767.36 });
        state.Surveys.Add(new SurveyStation { Md_m = 3220, Inc_deg = 90, Azi_deg = 168,  Tvd_m = 2907.32 });
        state.Surveys.Add(new SurveyStation { Md_m = 5423, Inc_deg = 89.5, Azi_deg = 180,  Tvd_m = 2917 });

        // ANNULUS (casing 0–620; open hole 620–5000)
        state.Annulus.Clear();
        state.Annulus.Add(new AnnulusSection { FromMD_m = 0,   ToMD_m = 615,  HoleOrCasingOD_mm = 226.6, Name = "Casing" });
        state.Annulus.Add(new AnnulusSection { FromMD_m = 615, ToMD_m = 5423, HoleOrCasingOD_mm = 159, Name = "Open Hole" });

        // WINDOW (pore/frac at lateral TVD)
        state.Window.Pore = new GradientPoint { TVD_m = 2910, Gradient_kgpm3perm = 1320 };
        state.Window.Frac = new GradientPoint { TVD_m = 3423.03, Gradient_kgpm3perm = 2000 };
        
        // TRIP SETTINGS
        state.Settings.StartMD_m     = 5423;
        state.Settings.EndMD_m       = 0;
        state.Settings.Step_m        = 100;
        state.Settings.CrackFloatsPressure_kPa = 2100;
        state.Settings.BaseMudDensity_kgpm3 = 1250;
        state.Settings.DesiredOverKillDensity_kgpm3 = 70;
        
        //ECD Mud Cap
        // Optional: set sensible defaults for ECD Mud Cap
        // state.EcdMudCap.TargetESD_kgpm3        = 1320;
        // state.EcdMudCap.BaseMudDensity_kgpm3   = 1250;
        // state.EcdMudCap.SlugDensity_kgpm3      = 1800;
        // state.EcdMudCap.BalancingDensity_kgpm3 = 1800;
        // state.EcdMudCap.DryPipeDensity_kgpm3   = 2120;
        // state.EcdMudCap.DryPipeVolume_m3       = 1.8;
        //
        // state.EcdMudCap.ControlTVD_m           = 2910;
        // state.EcdMudCap.FinalSlugTopTVD_m      = 2040;
        // state.EcdMudCap.Step_m                 = 10;
        //
        // state.EcdMudCap.StartBitMD_m           = 4200;
        // state.EcdMudCap.EndBitMD_m             = 0;
        //
        // // Leave volumes null so the VM/service can design them
        // state.EcdMudCap.SlugInitialTopTVD_m    = null;
        // state.EcdMudCap.SlugVolume_m3          = null;
        // state.EcdMudCap.BalancingVolume_m3     = null;
        // state.EcdMudCap.DryPipeVolume_m3       = null;
        
        
    }

    public void Save(ProjectState state)
    {
        Console.WriteLine("Hey I'm trying to save");
    }
}