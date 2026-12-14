using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace PlaylistDownloader.Engine;

/// <summary>Reads and writes the iTunes-style tags of an .m4a file.</summary>
public sealed class Mp4Tags
{
    private sealed record Atom(string Type, int Start, int Header, int Size)
    {
        public int End => Start + Size;
    }

    private const string UriKey = "----:com.apple.iTunes:SPOTIFY_URI";
    private readonly byte[] _file;
    private readonly Atom _moov;
    private readonly List<(string Key, byte[] Atom)> _items = [];

    public double Seconds { get; }

    private Mp4Tags(byte[] file)
    {
        _file = file;
        var top = Children(file, 0, file.Length);
        _moov = top.FirstOrDefault(a => a.Type == "moov") ?? throw new InvalidDataException("not an M4A file");
        var mvhd = Find(_moov, "mvhd") ?? throw new InvalidDataException("no duration");
        var p = mvhd.Start + mvhd.Header;
        var wide = file[p] == 1;
        double scale = U32(file, p + (wide ? 20 : 12));
        double length = wide ? BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(p + 24)) : U32(file, p + 16);
        Seconds = scale > 0 ? length / scale : 0;
        var ilst = Find(_moov, "udta") is { } udta && Find(udta, "meta") is { } meta ? Find(meta, "ilst") : null;
        if (ilst == null) return;
        foreach (var item in Children(file, ilst.Start + ilst.Header, ilst.End))
        {
            var key = item.Type;
            if (key == "----")
            {
                var parts = Children(file, item.Start + item.Header, item.End);
                string Read(string type) => parts.FirstOrDefault(a => a.Type == type) is { } a
                    ? Encoding.UTF8.GetString(file, a.Start + a.Header + 4, a.Size - a.Header - 4) : "";
                key = $"----:{Read("mean")}:{Read("name")}";
            }
            _items.Add((key, file[item.Start..item.End]));
        }
    }

    public static Mp4Tags Load(string path) => new(File.ReadAllBytes(path));

    /// <summary>The Spotify ID inside the file: "" when it has none, null when it isn't playable.</summary>
    public static string? Identity(string path)
    {
        try
        {
            if (!File.Exists(path) || Common.IsLink(path) || new FileInfo(path).Length == 0) return null;
            var tags = Load(path);
            return tags.Seconds > 0 ? tags.SpotifyUri ?? "" : null;
        }
        catch (Exception e) when (Damaged(e))
        {
            return null;
        }
    }

    /// <summary>The errors a broken or unreadable file causes.</summary>
    public static bool Damaged(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or IndexOutOfRangeException or OverflowException;

    public string? SpotifyUri => Text(UriKey);

    public byte[]? Cover => Payload("covr");

    public string? Text(string key) => Payload(key) is { } data ? Encoding.UTF8.GetString(data) : null;

    private byte[]? Payload(string key)
    {
        var item = _items.FirstOrDefault(i => i.Key == key).Atom;
        if (item == null) return null;
        var data = Children(item, 8, item.Length).FirstOrDefault(a => a.Type == "data");
        return data == null ? null : item[(data.Start + data.Header + 8)..data.End];
    }

    /// <summary>Sets a tag; returns true when the file would change.</summary>
    private bool Set(string key, int type, byte[] payload, bool overwrite)
    {
        var index = _items.FindIndex(i => i.Key == key);
        if (index >= 0 && !overwrite) return false;
        var data = Box("data", [.. Be(type), .. Be(0), .. payload]);
        byte[] atom;
        if (key.StartsWith("----:"))
        {
            var parts = key.Split(':');
            atom = Box("----", [.. Box("mean", [.. Be(0), .. Encoding.UTF8.GetBytes(parts[1])]),
                                .. Box("name", [.. Be(0), .. Encoding.UTF8.GetBytes(parts[2])]), .. data]);
        }
        else atom = Box(key, data);
        if (index < 0) _items.Add((key, atom));
        else if (_items[index].Atom.SequenceEqual(atom)) return false;
        else _items[index] = (key, atom);
        return true;
    }

    /// <summary>Tags one song from its _tracks.json entry. Returns true when the file was changed.</summary>
    public static bool Write(string path, Track track, byte[]? cover = null, string? genre = null,
                             string? playlist = null, bool overwrite = true)
    {
        var tags = Load(path);
        var changed = false;
        void Put(string key, string value) => changed |= tags.Set(key, 1, Encoding.UTF8.GetBytes(value), overwrite);
        Put("©nam", track.title);
        Put("©ART", string.Join(", ", track.artists));
        if (!string.IsNullOrEmpty(track.album)) Put("©alb", track.album);
        if (track.album_artists.Count > 0) Put("aART", string.Join(", ", track.album_artists));
        if (track.year is > 0) Put("©day", track.year.Value.ToString());
        if (track.track_no is int n && n > 0)
            changed |= tags.Set("trkn", 0, [0, 0, (byte)(n >> 8), (byte)n, 0, 0, 0, 0], overwrite);
        if (track.disc_no is int d && d > 0)
            changed |= tags.Set("disk", 0, [0, 0, (byte)(d >> 8), (byte)d, 0, 0], overwrite);
        if (track.@explicit is bool e) changed |= tags.Set("rtng", 21, [(byte)(e ? 1 : 0)], overwrite);
        if (!string.IsNullOrEmpty(genre)) Put("©gen", genre);
        if (!string.IsNullOrEmpty(playlist)) Put("©grp", playlist);
        if (track.uri.StartsWith("spotify:")) Put(UriKey, track.uri);
        if (cover is { Length: > 4 })
            changed |= tags.Set("covr", cover[0] == 0x89 && cover[1] == 'P' ? 14 : 13, cover, overwrite);
        if (changed) Common.AtomicWrite(path, tags.Build());  // a forced stop can't corrupt the original
        return changed;
    }

    private byte[] Build()
    {
        var ilst = Box("ilst", _items.SelectMany(i => i.Atom).ToArray());
        var hdlr = Box("hdlr", [.. Be(0), .. Be(0), .. "mdirappl"u8, .. Be(0), .. Be(0), 0]);
        var meta = Box("meta", [.. Be(0), .. hdlr, .. ilst]);

        var others = Children(_file, _moov.Start + _moov.Header, _moov.End);
        var udta = others.FirstOrDefault(a => a.Type == "udta");
        var udtaBody = new List<byte>();
        if (udta != null)
            foreach (var child in Children(_file, udta.Start + udta.Header, udta.End).Where(a => a.Type != "meta"))
                udtaBody.AddRange(_file[child.Start..child.End]);
        udtaBody.AddRange(meta);
        var body = new List<byte>();
        foreach (var child in others.Where(a => a.Type != "udta"))
            body.AddRange(_file[child.Start..child.End]);
        body.AddRange(Box("udta", [.. udtaBody]));
        var moov = Box("moov", [.. body]);

        // the audio moves when the header before it changes size, so its offset tables must follow
        ShiftOffsets(moov, 8, moov.Length, moov.Length - _moov.Size, _moov.End);
        return [.. _file.AsSpan(0, _moov.Start), .. moov, .. _file.AsSpan(_moov.End)];
    }

    private static void ShiftOffsets(byte[] data, int start, int end, int delta, int after)
    {
        foreach (var atom in Children(data, start, end))
        {
            if (atom.Type is "trak" or "mdia" or "minf" or "stbl")
                ShiftOffsets(data, atom.Start + atom.Header, atom.End, delta, after);
            if (atom.Type is not ("stco" or "co64")) continue;
            var wide = atom.Type == "co64";
            var p = atom.Start + atom.Header + 4;
            var count = (int)U32(data, p);
            for (var i = 0; i < count; i++)
            {
                var at = p + 4 + i * (wide ? 8 : 4);
                if (wide)
                {
                    var v = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at));
                    if (v >= (ulong)after) BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(at), (ulong)((long)v + delta));
                }
                else
                {
                    var v = U32(data, at);
                    if (v >= (uint)after) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), checked((uint)(v + delta)));
                }
            }
        }
    }

    private static uint U32(byte[] d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at));

    private static byte[] Be(int value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        return b;
    }

    private static byte[] Box(string type, byte[] body) => [.. Be(body.Length + 8), .. Encoding.Latin1.GetBytes(type), .. body];

    private static List<Atom> Children(byte[] data, int start, int end)
    {
        var list = new List<Atom>();
        for (var at = start; at + 8 <= end;)
        {
            long size = U32(data, at);
            var header = 8;
            if (size == 1 && at + 16 <= end) (size, header) = ((long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at + 8)), 16);
            else if (size == 0) size = end - at;
            if (size < header || at + size > end) break;  // cut off or padded: stop here
            list.Add(new Atom(Encoding.Latin1.GetString(data, at + 4, 4), at, header, (int)size));
            at += (int)size;
        }
        return list;
    }

    private Atom? Find(Atom parent, string type) =>
        Children(_file, parent.Start + parent.Header + (parent.Type == "meta" ? 4 : 0), parent.End)
            .FirstOrDefault(a => a.Type == type);
}
