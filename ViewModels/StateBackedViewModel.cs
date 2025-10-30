using System;
using System.ComponentModel;
using JoshWellControl.Models;
using JoshWellControl.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;

namespace JoshWellControl.ViewModels;



public abstract class StateBackedViewModel : ObservableObject, IDisposable
{
    protected ProjectState State { get; set; }
    protected readonly DefaultsService? Storage; // or IStorage
    protected readonly IMessenger Bus;          // optional cross-VM messaging

    protected StateBackedViewModel(ProjectState state,
                                   DefaultsService? storage = null,
                                   IMessenger? bus = null)
    {
        State    = state;
        Storage  = storage;
        Bus      = bus ?? WeakReferenceMessenger.Default;
    }

    // Called by parent (or page) when the VM is shown
    public virtual void Activate() { }
    // Called when the VM is going away
    public virtual void Deactivate() { }

    // Required: copy FROM ProjectState INTO this VM’s observable props
    public abstract void LoadFromState();

    // Required: copy FROM this VM’s observable props INTO ProjectState
    public abstract void FlushToState();

    // Optional persistence helper
    protected void Save()
    {
        if (Storage != null) Storage.Save(State);
    }
    
    public virtual void Dispose() => Bus.UnregisterAll(this);
    protected static void Log(string msg) => Debug.WriteLine($"[SimVM] {DateTime.Now:HH:mm:ss.fff} {msg}");



    // Helpers to safely hook/unhook observable collections
    protected static void Hook<T>(ObservableCollection<T> col,
                                  NotifyCollectionChangedEventHandler handler,
                                  PropertyChangedEventHandler? itemHandler = null)
        where T : INotifyPropertyChanged
    {
        col.CollectionChanged += handler;
        if (itemHandler is null) return;

        foreach (var item in col)
            item.PropertyChanged += itemHandler;
    }

    protected static void Unhook<T>(ObservableCollection<T> col,
                                    NotifyCollectionChangedEventHandler handler,
                                    PropertyChangedEventHandler? itemHandler = null)
        where T : INotifyPropertyChanged
    {
        col.CollectionChanged -= handler;
        if (itemHandler is null) return;

        foreach (var item in col)
            item.PropertyChanged -= itemHandler;
    }
}
