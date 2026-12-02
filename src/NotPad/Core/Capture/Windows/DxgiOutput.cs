namespace NotPad.Core.Capture.Windows;

/// <summary>One monitor as DXGI numbers it: the adapter it hangs off, its index on that adapter, and the adapter's PCI vendor.</summary>
internal sealed record DxgiOutput(int AdapterIndex, int OutputIndex, string DeviceName, CaptureRegion DesktopBounds, uint VendorId);
