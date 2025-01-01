# serial-scale-monitor

A C# and .NET library, with a small demo app, that keeps a Windows application continuously connected
to an industrial scale over a serial port and always holds the current stable weight. Early scaffold.

Clicking "read the weight" becomes reading a value that is already there, not triggering a fresh weigh.

It ships with a built in mock scale, so it runs and demonstrates the whole behaviour with no hardware
attached.

```bash
dotnet run --project demo -- --mock
```

C# 12, .NET 8, System.IO.Ports. No vendor drivers.
