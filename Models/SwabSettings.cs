namespace JoshWellControl.Models;

public sealed class SwabSettings
{
	public SwabModelType Model { get; set; } = SwabModelType.SimpleBingham;
	public double PlasticVisc_Pa_s { get; set; } // PV in Pa·s (convert from cP)
	public double YieldStress_Pa { get; set; } // YP in Pa
	public double TripSpeed_mps { get; set; } // hoisting speed
	public double ToolJointOD_mm { get; set; } // used in peak swab zones
}