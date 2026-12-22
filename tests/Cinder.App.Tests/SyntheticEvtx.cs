using System.Text;

namespace Cinder.App.Tests;

/// <summary>Builds a small, valid .evtx file (one chunk) so event log tests need no recorded evidence.</summary>
internal static class SyntheticEvtx
{
    public sealed record Ev(long Id, DateTimeOffset Time, string Provider, int EventId, string Channel, string? UserSid, (string Name, string Value)[] Data, bool Corrupt = false);

    public static byte[] Build(params Ev[] events)
    {
        var chunk = new byte[65536];
        var pos = 512;
        var last = 512;
        foreach (var e in events)
        {
            last = pos;
            var start = pos;
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(0x00002a2a); w.Write(0); w.Write(e.Id); w.Write(e.Time.UtcDateTime.ToFileTimeUtc());
            Fragment(w, start, e);
            if (e.Corrupt) { ms.Position = 28; w.Write((byte)0x7E); w.Write((byte)0x7E); ms.Position = ms.Length; }
            while ((ms.Length + 4) % 8 != 0) w.Write((byte)0);
            var size = (int)ms.Length + 4;
            w.Write(size); ms.Position = 4; w.Write(size);
            ms.ToArray().CopyTo(chunk, pos);
            pos += size;
        }
        var c = new BinaryWriter(new MemoryStream(chunk));
        c.Write("ElfChnk\0"u8);
        c.Write(events[0].Id); c.Write(events[^1].Id); c.Write(events[0].Id); c.Write(events[^1].Id);
        c.Write(128); c.Write(last); c.Write(pos); c.Write(Crc(chunk.AsSpan(512, pos - 512)));
        c.BaseStream.Position = 124;
        c.Write(Crc([.. chunk[..120], .. chunk[128..512]]));
        var head = new byte[4096];
        var h = new BinaryWriter(new MemoryStream(head));
        h.Write("ElfFile\0"u8); h.Write(0L); h.Write(0L); h.Write(events[^1].Id + 1);
        h.Write(128); h.Write((short)1); h.Write((short)3); h.Write((short)4096); h.Write((short)1);
        h.BaseStream.Position = 124; h.Write(Crc(head.AsSpan(0, 120)));
        return [.. head, .. chunk];
    }

    private static uint Crc(ReadOnlySpan<byte> d)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in d) { crc ^= b; for (var k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1)); }
        return ~crc;
    }

    private static void Fragment(BinaryWriter w, int recordStart, Ev e)
    {
        // Every record carries its own template definition, with nothing left to substitute.
        w.Write((byte)0x0F); w.Write((byte)1); w.Write((byte)1); w.Write((byte)0);
        w.Write((byte)0x0C); w.Write((byte)1); w.Write((int)e.Id + 1000);
        w.Write(recordStart + (int)w.BaseStream.Position + 4);
        w.Write(0); w.Write((int)e.Id + 1000); w.Write(new byte[12]);
        var bodySizeAt = w.BaseStream.Position; w.Write(0);
        w.Write((byte)0x0F); w.Write((byte)1); w.Write((byte)1); w.Write((byte)0);
        void Name(string n)
        {
            var here = recordStart + (int)w.BaseStream.Position + 4;
            w.Write(here); w.Write(0); w.Write((short)0); w.Write((short)n.Length); w.Write(Encoding.Unicode.GetBytes(n)); w.Write((short)0);
        }
        void Str(string s) { w.Write((byte)5); w.Write((byte)1); w.Write((short)s.Length); w.Write(Encoding.Unicode.GetBytes(s)); }
        void El(string n, (string, string)[] at, Action? body)
        {
            w.Write((byte)(at.Length > 0 ? 0x41 : 0x01)); w.Write((short)-1);
            var sizeAt = w.BaseStream.Position; w.Write(0);
            Name(n);
            if (at.Length > 0)
            {
                var asz = w.BaseStream.Position; w.Write(0);
                for (var i = 0; i < at.Length; i++) { w.Write((byte)(i < at.Length - 1 ? 0x46 : 0x06)); Name(at[i].Item1); Str(at[i].Item2); }
                var end0 = w.BaseStream.Position; w.BaseStream.Position = asz; w.Write((int)(end0 - asz - 4)); w.BaseStream.Position = end0;
            }
            if (body is null) w.Write((byte)3);
            else { w.Write((byte)2); body(); w.Write((byte)4); }
            var end = w.BaseStream.Position; w.BaseStream.Position = sizeAt; w.Write((int)(end - sizeAt - 4)); w.BaseStream.Position = end;
        }
        El("Event", [("xmlns", "http://schemas.microsoft.com/win/2004/08/events/event")], () =>
        {
            El("System", [], () =>
            {
                El("Provider", [("Name", e.Provider)], null);
                El("EventID", [], () => Str(e.EventId.ToString()));
                El("Level", [], () => Str("0"));
                El("Keywords", [], () => Str("0x8020000000000000"));
                El("TimeCreated", [("SystemTime", e.Time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff"))], null);
                El("EventRecordID", [], () => Str(e.Id.ToString()));
                El("Execution", [("ProcessID", "4"), ("ThreadID", "8")], null);
                El("Channel", [], () => Str(e.Channel));
                El("Computer", [], () => Str("LAB-PC"));
                if (e.UserSid is { } sid) El("Security", [("UserID", sid)], null); else El("Security", [], null);
            });
            El("EventData", [], () => { foreach (var (n, v) in e.Data) El("Data", [("Name", n)], () => Str(v)); });
        });
        w.Write((byte)0);
        var bodyEnd = w.BaseStream.Position; w.BaseStream.Position = bodySizeAt; w.Write((int)(bodyEnd - bodySizeAt - 4)); w.BaseStream.Position = bodyEnd;
        w.Write(0);
        w.Write((byte)0);
    }
}
