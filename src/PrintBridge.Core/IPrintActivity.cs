namespace PrintBridge.Core;

/// <summary>What the PC app needs to know about live print traffic, so the view model can be tested with a fake.</summary>
public interface IPrintActivity
{
    /// <summary>Remote Desktop connections whose PrintBridge add-in has authenticated.</summary>
    int ConnectedLinks { get; }

    /// <summary>Jobs currently being handed to a printer.</summary>
    int ActiveJobs { get; }

    /// <summary>Raised (on any thread) when either number changes.</summary>
    event Action? Changed;
}
