using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using JoshWellControl.Views;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class StepDetailsPage : ContentPage
{
	private readonly WellDiagramDrawable _drawable = new();
	public StepDetailsPage()
	{
		InitializeComponent();
		WellView.Drawable = _drawable;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();

		var vm = BindingContext as StepDetailsViewModel;
		_drawable.SetStep(vm?.Step);
		_drawable.FixedTdTvd_m = (vm?.Step?.BottomTVD_m ?? 0) > 0 ? vm.Step.BottomTVD_m : 0;
		WellView.Drawable = _drawable;            // x:Name="WellView" in XAML
		WellView.Invalidate();                    // force initial draw
	}
}