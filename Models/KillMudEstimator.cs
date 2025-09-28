using System;

namespace JoshWellControl.Models;

public static class KillMudEstimator
{
	private const double PaPerLbPer100ft2 = 0.4788;
	private const double g600 = 1022.0; // s^-1
	private const double g300 = 511.0;  // s^-1

	// From 600/300 -> (K,n)
	public static (double K, double n) PL_From600_300(double th600, double th300)
	{
		double tau600 = th600 * PaPerLbPer100ft2;
		double tau300 = th300 * PaPerLbPer100ft2;
		double n = Math.Log(tau600 / Math.Max(tau300, 1e-12)) / Math.Log(g600 / g300);
		double K = tau300 / Math.Pow(g300, n);
		return (K, n);
	}

	// Density-scaled rheology (keep n, scale K by (rho1/rho0)^alpha)
	public static (double K1, double n1, double th600_1, double th300_1)
		FromDensityScaling(double rho0, double th600_0, double th300_0,
			double rho1, double alpha = 1.0)
	{
		var (K0, n0) = PL_From600_300(th600_0, th300_0);
		double scale = Math.Pow(Math.Max(rho1, 1e-9) / Math.Max(rho0, 1e-9), alpha);
		double K1 = K0 * scale;
		double n1 = n0;

		double tau600_1 = K1 * Math.Pow(g600, n1);
		double tau300_1 = K1 * Math.Pow(g300, n1);
		double th600_1 = tau600_1 / PaPerLbPer100ft2;
		double th300_1 = tau300_1 / PaPerLbPer100ft2;

		return (K1, n1, th600_1, th300_1);
	}

	// Optional: derive PV/YP for Bingham-style displays from synthesized 600/300
	public static (double PV_mPa_s, double YP_Pa) PVYP_From600_300(double th600, double th300)
	{
		double PV_mPa_s = Math.Max(th600 - th300, 0.0);             // ≡ cP
		double YP_lb100 = Math.Max(2.0 * th300 - th600, 0.0);
		double YP_Pa = YP_lb100 * PaPerLbPer100ft2;
		return (PV_mPa_s, YP_Pa);
	}
}