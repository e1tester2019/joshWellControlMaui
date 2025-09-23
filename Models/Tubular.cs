using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class Tubular : ObservableObject
{
	[ObservableProperty] private string name = "";
	[ObservableProperty] private double outerDiameter_mm;
	[ObservableProperty] private double innerDiameter_mm;
	[ObservableProperty] private double length_m;
		
	public double Capacity_m3perm => Math.Pow(InnerDiameter_mm, 2) * 0.0007854 / 1000;
	public double Displacement_m3perm => (Math.Pow(OuterDiameter_mm,2) - Math.Pow(InnerDiameter_mm, 2)) * 0.0007854 / 1000;
}