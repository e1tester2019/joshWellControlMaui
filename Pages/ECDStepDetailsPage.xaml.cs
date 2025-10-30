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

public partial class ECDStepDetailsPage : ContentPage
{
	private readonly WellDiagramDrawable _drawable = new();
	
	public ECDStepDetailsPage()
	{
		InitializeComponent();
		WellView.Drawable = _drawable;
	}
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