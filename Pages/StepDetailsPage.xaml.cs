using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using JoshWellControl.ViewModels;
using JoshWellControl.Views;
using Microsoft.Maui.ApplicationModel;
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

	// protected override void OnAppearing()
	// {
	// 	base.OnAppearing();
	//
	// 	var vm = BindingContext as StepDetailsViewModel;
	// 	_drawable.SetStep(vm?.Step);
	// 	_drawable.FixedTdTvd_m = (vm?.Step?.BottomTVD_m ?? 0) > 0 ? vm.Step.BottomTVD_m : 0;
	// 	WellView.Drawable = _drawable;            // x:Name="WellView" in XAML
	// 	WellView.Invalidate();                    // force initial draw
	// }
	
	protected override void OnAppearing()
	{
		base.OnAppearing();

		WeakReferenceMessenger.Default.Register<DiagramRefreshMessage>(
			this,
			(_, m) =>
			{
				var (step, fixedTd) = m.Value;
				MainThread.BeginInvokeOnMainThread(() =>
				{
					_drawable.SetStep(step);
					_drawable.FixedTdTvd_m = fixedTd
					                         ?? step?.BottomTVD_m
					                         ?? _drawable.FixedTdTvd_m;
					WellView.Invalidate();
				});
			});

		// kick initial draw
		if (BindingContext is StepDetailsViewModel vm)
			vm.RefreshDiagram();
	}

	protected override void OnDisappearing()
	{
		WeakReferenceMessenger.Default.Unregister<DiagramRefreshMessage>(this);
		base.OnDisappearing();
	}
}