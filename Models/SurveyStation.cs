using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public partial class SurveyStation : ObservableObject
{
	[ObservableProperty] private double md_m;
	[ObservableProperty] private double inc_deg;
	[ObservableProperty] private double azi_deg;
	[ObservableProperty] private double tvd_m;
}