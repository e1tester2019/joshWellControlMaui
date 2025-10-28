using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;

namespace JoshWellControl.Pages;

public partial class EcdMudCapPage : ContentPage
{
	private EcdMudCapViewModel? _vm;

	public EcdMudCapPage()
	{
		InitializeComponent();
	}
	
	public EcdMudCapPage(EcdMudCapViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
	
	protected override void OnBindingContextChanged()
	{
		base.OnBindingContextChanged();

		if (_vm != null)
			_vm.Steps.CollectionChanged -= OnStepsChanged;

		_vm = BindingContext as EcdMudCapViewModel;

		if (_vm != null)
			_vm.Steps.CollectionChanged += OnStepsChanged;
	}

	private void OnStepsChanged(object? sender, NotifyCollectionChangedEventArgs e)
		=> MainThread.BeginInvokeOnMainThread(() => gfx.Invalidate());

	protected override void OnAppearing()
	{
		base.OnAppearing();
		_vm?.Activate();
	}

	protected override void OnDisappearing()
	{
		_vm?.Deactivate();
		base.OnDisappearing();
	}
}