namespace Cinder.App.ViewModels.Tools;

// ===================== USB history (SYSTEM hive) =====================

public sealed partial class UsbHistoryTool
{
    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var opened = HiveReader.Load(path);
        return opened.Finish(Parse(opened.Hive, path, ct));
    }

    private static ParseResult Parse(global::Registry.RegistryHive hive, string path, CancellationToken ct)
    {
        var sets = HiveReader.ControlSets(hive);
        if (sets.Count == 0)
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} has no ControlSet keys, so it is not a SYSTEM hive. " +
                "USB history reads Windows\\System32\\config\\SYSTEM.");
        }

        var rows = new List<object>();
        var found = false;
        foreach (var set in sets)
        {
            ct.ThrowIfCancellationRequested();
            // USBSTOR is Enum\USBSTOR\<device class>\<instance, usually the serial number>.
            var root = hive.GetKey($@"{set.KeyName}\Enum\USBSTOR");
            if (root is null) continue;
            found = true;
            foreach (var classKey in root.SubKeys)
            {
                foreach (var instance in classKey.SubKeys)
                {
                    rows.Add(new
                    {
                        ControlSet = set.KeyName,
                        DeviceClass = classKey.KeyName,
                        Instance = instance.KeyName,
                        FriendlyName = HiveReader.Value(instance, "FriendlyName"),
                        Mfg = HiveReader.Value(instance, "Mfg"),
                        DeviceDesc = HiveReader.Value(instance, "DeviceDesc"),
                        // The key's last-write time. Windows rewrites these keys, so it is not a
                        // first-connected or last-connected time and is not labelled as one.
                        KeyLastWrite = HiveReader.LastWrite(instance),
                    });
                }
            }
        }

        var note = !found
            ? "This SYSTEM hive has no Enum\\USBSTOR key: no USB storage device is recorded in it."
            : rows.Count == 0 ? "The USBSTOR key is present but lists no devices." : null;
        return new ParseResult(rows, false, null, note);
    }
}
