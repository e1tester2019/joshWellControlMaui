using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public partial class Models
{
	public sealed partial class Tubular : ObservableObject
	{
		[ObservableProperty] private string name = "";
		[ObservableProperty] private double outerDiameter_mm;
		[ObservableProperty] private double innerDiameter_mm;
		[ObservableProperty] private double length_m;
	}

	public sealed partial class DrillStringSection : ObservableObject
	{
		[ObservableProperty] private Tubular tubular = new();
		[ObservableProperty] private double fromMD_m;
		[ObservableProperty] private double toMD_m;

		public double Length_m => ToMD_m - FromMD_m;

		public DrillStringSection()
		{
			// Recompute Length_m when Tubular or MDs change
			PropertyChanged += (_, e) =>
			{
				if (e.PropertyName is nameof(FromMD_m) or nameof(ToMD_m))
					OnPropertyChanged(nameof(Length_m));
			};

			// Also listen for Tubular length changes
			Tubular.PropertyChanged += (_, e) =>
			{
				if (e.PropertyName == nameof(Tubular.Length_m))
					OnPropertyChanged(nameof(Length_m));
			};
		}
	}



	public sealed class AnnulusSection
	{
		public string Name { get; set; } = "";
		public double FromMD_m { get; set; }
		public double ToMD_m { get; set; }

		public double HoleOrCasingOD_mm { get; set; } // annulus outer boundary
		// Pipe OD at these depths is inferred from DrillStringSection covering MD
	}

	public sealed class GradientPoint
	{
		public double TVD_m { get; set; }

		public double
			Gradient_kgpm3perm
		{
			get;
			set;
		} // Equivalent static density per meter (ρ_equiv); or store kPa/m if you prefer
		// If you’d rather store kPa/m: rename to Gradient_kPaPerM
	}

	public sealed class PressureWindow
	{
		public ObservableCollection<GradientPoint> Pore { get; } = new();
		public ObservableCollection<GradientPoint> Frac { get; } = new();
	}

	public sealed class SlugPlan
	{
		public double Density_kgpm3 { get; set; }
		public double TotalVolume_m3 { get; set; }
		public double PlaceAtMD_m { get; set; } // where you “load” the slug in string
	}

	public sealed class BackfillPlan
	{
		public double FixedVolume_m3 { get; set; }
		public double BackfillDensity_kgpm3 { get; set; } // for the fixed-volume phase
		public bool SwitchToBaseAfterFixed { get; set; } = true;
	}

	public sealed class TripSettings
	{
		public double StartMD_m { get; set; }
		public double EndMD_m { get; set; } // usually 0
		public double Step_m { get; set; } = 2.0;
		public double BaseMudDensity_kgpm3 { get; set; }
		public double InitialSABP_kPa { get; set; } // starting choke target
		public bool HoldSABPConstant { get; set; } = true; // else follow model feedback later
	}
	
	public sealed class TripInputs
	{
		public IList<SurveyStation> Surveys { get; set; } = new List<SurveyStation>();
		public IList<DrillStringSection> DrillString { get; set; } = new List<DrillStringSection>();
		public IList<AnnulusSection> Annulus { get; set; } = new List<AnnulusSection>();

		public SlugPlan Slug { get; set; } = new();
		public BackfillPlan Backfill { get; set; } = new();
		public TripSettings Settings { get; set; } = new();
	}

	public enum SwabModelType
	{
		SimpleBingham,
		PowerLawApprox
	}

	public sealed class SwabSettings
	{
		public SwabModelType Model { get; set; } = SwabModelType.SimpleBingham;
		public double PlasticVisc_Pa_s { get; set; } // PV in Pa·s (convert from cP)
		public double YieldStress_Pa { get; set; } // YP in Pa
		public double TripSpeed_mps { get; set; } // hoisting speed
		public double ToolJointOD_mm { get; set; } // used in peak swab zones
	}

	public sealed class TripStep
	{
		public double BitMD_m { get; init; }
		public double BitTVD_m { get; init; }
		public double ESDatBit_kgpm3 { get; init; }
		public double ESDatShoe_kgpm3 { get; init; }
		public double SABP_kPa { get; init; }
		public double SlugTopMD_m { get; init; }
		public double SlugBottomMD_m { get; init; }
		public double BackfillRemaining_m3 { get; init; }
	}

	public sealed class SurveyResult
	{
		public double MD_m { get; init; }
		public double Inc_deg { get; init; }
		public double Azi_deg { get; init; }

		public double TVD_m { get; init; }
		public double North_m { get; init; }
		public double East_m { get; init; }

		public double VS_m { get; init; }                 // Vertical Section along ref azimuth
		public double DLS_deg_per_30m { get; init; }      // Dogleg Severity
		public double BuildRate_deg_per_30m { get; init; } // ΔInc per 30m
		public double TurnRate_deg_per_30m { get; init; }  // ΔAzi per 30m (right-hand positive)
	}
	public enum RheologyModel { PowerLaw, Bingham }

	public sealed class SwabInput
	{
		// Fluid & rheology
		public double Rho_kgpm3 { get; set; }                 // mud density
		public RheologyModel Model { get; set; } = RheologyModel.PowerLaw;

		// Power-law (if Model = PowerLaw)
		public double? PL_K_Pa_s_n { get; set; }              // K [Pa·s^n]
		public double? PL_n { get; set; }                     // n [-]

		// Bingham (if Model = Bingham)
		public double? BG_YieldStress_Pa { get; set; }        // τy [Pa]
		public double? BG_PlasticVisc_Pa_s { get; set; }      // PV [Pa·s]

		// Hoisting & path
		public double HoistSpeed_mps { get; set; }            // up pipe speed
		public double StartMD_m { get; set; }                 // deeper MD
		public double EndMD_m { get; set; }                   // shallower MD
		public double Step_m { get; set; } = 5.0;             // integration step

		// Geometry fudge
		public double EccentricityFactor { get; set; } = 1.0; // 1.0..1.3 conservative bump

		// SABP guidance
		public double SabpSafetyFactor { get; set; } = 1.15;
	}
}