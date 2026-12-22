using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FlashCap;

namespace PartScanner.Services;

/// <summary>Live preview from a UVC device: webcam or HDMI-to-USB capture stick.</summary>
public sealed class CameraService : IAsyncDisposable
{
    CaptureDevice? _device;
    volatile byte[]? _latest;

    /// <summary>Raised on a capture thread with encoded image bytes (JPEG or BMP).</summary>
    public event Action<byte[]>? FrameArrived;

    public string? ActiveMode { get; private set; }

    public static IReadOnlyList<string> DeviceNames() =>
        new CaptureDevices().EnumerateDescriptors()
            .Where(d => d.Characteristics.Any(Usable))
            .Select(d => d.Name).Distinct().ToList();

    static bool Usable(VideoCharacteristics c) => c.PixelFormat != PixelFormats.Unknown;

    public async Task StartAsync(string name)
    {
        await StopAsync();
        var desc = new CaptureDevices().EnumerateDescriptors().FirstOrDefault(d => d.Name == name)
                   ?? throw new InvalidOperationException("Camera niet gevonden: " + name);
        // Highest resolution, then prefer JPEG (cheap to decode) and a usable frame rate.
        var ch = desc.Characteristics.Where(Usable)
            .OrderByDescending(c => (long)c.Width * c.Height)
            .ThenByDescending(c => c.PixelFormat == PixelFormats.JPEG)
            .ThenByDescending(c => c.FramesPerSecond.Numerator / (double)Math.Max(1, c.FramesPerSecond.Denominator))
            .FirstOrDefault() ?? throw new InvalidOperationException("Geen bruikbaar beeldformaat op " + name);
        ActiveMode = $"{ch.Width}x{ch.Height} {ch.PixelFormat} {ch.FramesPerSecond}";

        _device = await desc.OpenAsync(ch, scope =>
        {
            var img = scope.Buffer.ExtractImage();
            _latest = img;
            FrameArrived?.Invoke(img);
        });
        await _device.StartAsync();
    }

    /// <summary>The most recent full-resolution frame.</summary>
    public byte[]? Snapshot() => _latest;

    public async Task StopAsync()
    {
        if (_device == null) return;
        try { await _device.StopAsync(); } catch { }
        await _device.DisposeAsync();
        _device = null;
        ActiveMode = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
