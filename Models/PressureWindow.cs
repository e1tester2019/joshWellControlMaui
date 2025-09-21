namespace JoshWellControl.Models;

public sealed class PressureWindow
{
	// Single points = constant gradients vs TVD
	public GradientPoint Pore { get; set; } = new GradientPoint();
	public GradientPoint Frac { get; set; } = new GradientPoint();

	// Return constants; tvd is ignored by design
	public double PoreGradient_kgpm3AtTVD(double tvd)
		=> Pore?.Gradient_kgpm3perm ?? 0.0;

	public double FracGradient_kgpm3AtTVD(double tvd)
		=> Frac?.Gradient_kgpm3perm ?? 0.0;
}