// src/SerialScaleMonitor/SerialPortWrapper.cs
using System.IO.Ports;

namespace SerialScaleMonitor;

/// <summary>
/// <see cref="ISerialPort"/> over <see cref="SerialPort"/>. The only file in the library that
/// touches real hardware, which is what keeps the rest of it unit-testable.
/// </summary>
public sealed class SerialPortWrapper : ISerialPort
{
    private readonly SerialScaleOptions _options;
    private readonly object _gate = new();
    private SerialPort? _port;
    private bool _disposed;

    /// <summary>Creates a wrapper for the port described by <paramref name="options"/>.</summary>
    /// <param name="options">Validated port settings.</param>
    public SerialPortWrapper(SerialScaleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options.Clone();
    }

    /// <inheritdoc/>
    public string PortName => _options.PortName;

    /// <inheritdoc/>
    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _port is { IsOpen: true };
            }
        }
    }

    /// <inheritdoc/>
    public void Open()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_port is { IsOpen: true })
                return;

            // A half-open port from a previous failure must go before a fresh handle is taken.
            DisposePortLocked();

            var port = new SerialPort(_options.PortName, _options.BaudRate, _options.Parity, _options.DataBits, _options.StopBits)
            {
                ReadTimeout = (int)_options.ReadTimeout.TotalMilliseconds,
                WriteTimeout = (int)_options.ReadTimeout.TotalMilliseconds,
                // Indicators are send-only; asserting DTR/RTS keeps the ones that power their
                // opto-isolator from the handshake lines alive.
                DtrEnable = true,
                RtsEnable = true,
                Handshake = Handshake.None,
            };

            port.Open();
            port.DiscardInBuffer(); // drop whatever accumulated before we attached; it is a partial frame at best
            _port = port;
        }
    }

    /// <inheritdoc/>
    public void Close()
    {
        lock (_gate)
        {
            DisposePortLocked();
        }
    }

    /// <inheritdoc/>
    public int Read(Span<byte> buffer)
    {
        // Read outside the lock: Close() must be able to take the lock and tear the port down
        // while this call is parked in the driver.
        SerialPort? port;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            port = _port;
        }

        if (port is null || !port.IsOpen)
            return 0;

        try
        {
            return port.BaseStream.Read(buffer);
        }
        catch (TimeoutException ex)
        {
            // Port is fine, the indicator stopped sending. Typed so the reader recycles instead of dying.
            throw new ScaleStallException(_options.PortName, _options.ReadTimeout, ex);
        }
        catch (ObjectDisposedException)
        {
            // Close() ran underneath us; report a clean end of stream.
            return 0;
        }
        catch (InvalidOperationException)
        {
            // Same race, different .NET version.
            return 0;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            DisposePortLocked();
        }
    }

    private void DisposePortLocked()
    {
        var port = _port;
        _port = null;
        if (port is null)
            return;

        // A yanked USB port throws from both Close and Dispose; nothing useful to do but drop the handle.
        try { if (port.IsOpen) port.Close(); } catch (Exception) { /* ignore */ }
        try { port.Dispose(); } catch (Exception) { /* ignore */ }
    }
}
