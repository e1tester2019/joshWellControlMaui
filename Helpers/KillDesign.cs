using System;
using JoshWellControl.Services;

namespace JoshWellControl.Helpers;

// Put in a small “design” helper class, or inside NumericalTripModelService if you prefer.
public static class KillDesign
{
	private const double G = 9.81;

	// Generic bisection
	public static double SolveBisection(Func<double,double> f, double lo, double hi, double tol=1e-3, int iters=40)
	{
		double flo = f(lo), fhi = f(hi);
		if (double.IsNaN(flo) || double.IsNaN(fhi)) throw new InvalidOperationException("NaN in solver.");
		if (Math.Sign(flo) == Math.Sign(fhi))
			throw new InvalidOperationException("Bisection bounds must bracket the root.");

		for (int i = 0; i < iters; i++)
		{
			double mid = 0.5*(lo+hi);
			double fm  = f(mid);
			if (Math.Abs(fm) < tol) return mid;
			if (Math.Sign(fm) == Math.Sign(flo)) { lo = mid; flo = fm; } else { hi = mid; fhi = fm; }
		}
		return 0.5*(lo+hi);
	}

	// Compute annulus pressure at a target TVD after adding a surface backfill volume with density rhoKill.
	// This mirrors your stack initialization + AddBackfillFromSurface + PressureAtTvd_kPa.
	public static double PAtTvdAfterBackfill_kPa(
		double rhoBase, double rhoKill, double Vkill_m3,
		double bitMD, double targetTvd,
		Func<double,double> tvdOfMd,
		IGeometryService geom)
	{
		var ann = new NumericalTripModelService.Stack(
			NumericalTripModelService.Side.Annulus, geom, tvdOfMd);
		ann.SeedUniform(rhoBase, 0.0, bitMD);

		// add backfill at surface
		ann.AddBackfillFromSurface(rhoKill, Vkill_m3, bitMD);
		ann.EnsureInvariants(bitMD);

		// SABP = 0 for this “pre-pull” design pressure
		return ann.PressureAtTvd_kPa(0.0, bitMD, targetTvd);
	}

	public static double EcdFrom(double pressure_kPa, double tvd_m)
		=> tvd_m <= 1e-6 ? 0.0 : (pressure_kPa * 1000.0) / (G * tvd_m);
}