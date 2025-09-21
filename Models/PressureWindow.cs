namespace JoshWellControl.Models;

public sealed class PressureWindow
{
	public GradientPoint Pore { get; set; } =  new GradientPoint();
	public GradientPoint Frac { get; set; } =  new GradientPoint();
}