using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.X16Debugger.CustomMessage;
using BitMagic.X16Emulator;

namespace BitMagic.X16Debugger;

/// <summary>
/// Snapshots of the machine. They're held in memory and go when the ServiceManager is reset for the next launch, unless
/// they're saved to a file (see SavedStateFile), which can be loaded back into any session using the same emulator.
/// </summary>
internal class SnapshotManager
{
    private const int ThumbnailScale = 4; // 800x525 down to 200x131

    private readonly Emulator _emulator;
    private readonly StackManager _stackManager;
    private readonly List<SnapshotEntry> _snapshots = new();
    private readonly object _lock = new();
    private int _nextId = 1;

    public SnapshotManager(Emulator emulator, StackManager stackManager)
    {
        _emulator = emulator;
        _stackManager = stackManager;
    }

    /// <summary>
    /// Only call while the emulator is stopped.
    /// </summary>
    public SnapshotEntry Take()
    {
        var saved = _emulator.SaveState();

        // the call stack works out the source line, then is regenerated when VSCode next asks for it
        _stackManager.GenerateCallStack();
        var frame = _stackManager.CallStack.FirstOrDefault()?.StackFrame;
        _stackManager.Invalidate();

        var address = AddressFunctions.GetDebuggerAddressDisplayString(_emulator.Pc, _emulator.Memory[0x00], _emulator.Memory[0x01]);
        var location = frame?.Source?.Name != null ? $" {frame.Source.Name}:{frame.Line}" : "";

        lock (_lock)
        {
            var entry = new SnapshotEntry
            {
                Id = _nextId++,
                Name = $"Frame {_emulator.Vera.Frame_Count}, PC {address}{location}",
                Created = DateTime.Now,
                Frame = _emulator.Vera.Frame_Count,
                BeamX = _emulator.Vera.Beam_X,
                BeamY = _emulator.Vera.Beam_Y,
                Thumbnail = Convert.ToBase64String(ImageFile.ToPng(Thumbnail(ScreenRequestHandler.Render(_emulator, true, new RgbaImage(800, 525))))),
                Screen = ImageFile.ToPng(ScreenRequestHandler.Render(_emulator, false, new RgbaImage(640, 480))),
                State = saved
            };

            _snapshots.Add(entry);
            return entry;
        }
    }

    public List<SnapshotEntry> Snapshots
    {
        get
        {
            lock (_lock)
                return _snapshots.ToList();
        }
    }

    public SnapshotEntry? Get(int id)
    {
        lock (_lock)
            return _snapshots.FirstOrDefault(i => i.Id == id);
    }

    public bool Delete(int id)
    {
        lock (_lock)
            return _snapshots.RemoveAll(i => i.Id == id) != 0;
    }

    /// <summary>
    /// Saves a snapshot to a file, with the instruction history only if includeHistory is set. Returns an error, or
    /// null if it worked.
    /// </summary>
    public string? Save(int id, string path, bool includeHistory)
    {
        var entry = Get(id);

        if (entry == null)
            return $"Snapshot {id} doesn't exist.";

        var info = new SnapshotFileInfo
        {
            Name = entry.Name,
            Created = entry.Created,
            BeamX = entry.BeamX,
            BeamY = entry.BeamY,
            RomSha256 = _emulator.RomHash()
        };

        var extras = new List<(string Name, byte[] Data)>
        {
            (ThumbnailFile, Convert.FromBase64String(entry.Thumbnail))
        };

        if (entry.Screen.Length != 0)
            extras.Add((ScreenFile, entry.Screen));

        var fullPath = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);

        using var stream = File.Create(fullPath);
        SavedStateFile.Write(stream, entry.State, info, extras, includeHistory);

        return null;
    }

    /// <summary>
    /// Loads a snapshot from a file and adds it to the list, ready to restore. Throws if it can't be read or won't
    /// fit this emulator. warning is set if it was taken with a different ROM.
    /// </summary>
    public SnapshotEntry Load(string path, out string? warning)
    {
        SnapshotFileContents contents;

        using (var stream = File.OpenRead(path))
            contents = SavedStateFile.Read(stream);

        if (!_emulator.CanRestore(contents.State, out var error))
            throw new InvalidDataException(error);

        warning = contents.Info.RomSha256 != null && contents.Info.RomSha256 != _emulator.RomHash()
            ? "It was taken with a different ROM, so the program may not run properly after restoring it."
            : null;

        contents.Files.TryGetValue(ThumbnailFile, out var thumbnail);
        contents.Files.TryGetValue(ScreenFile, out var screen);

        lock (_lock)
        {
            var entry = new SnapshotEntry
            {
                Id = _nextId++,
                Name = string.IsNullOrEmpty(contents.Info.Name) ? Path.GetFileNameWithoutExtension(path) : contents.Info.Name,
                Created = contents.Info.Created,
                Frame = contents.Info.Frame,
                BeamX = contents.Info.BeamX,
                BeamY = contents.Info.BeamY,
                Thumbnail = thumbnail != null ? Convert.ToBase64String(thumbnail) : "",
                Screen = screen ?? [],
                State = contents.State
            };

            _snapshots.Add(entry);
            return entry;
        }
    }

    private const string ThumbnailFile = "thumbnail.png";
    private const string ScreenFile = "screen.png";

    public bool Rename(int id, string name)
    {
        lock (_lock)
        {
            var entry = _snapshots.FirstOrDefault(i => i.Id == id);

            if (entry == null)
                return false;

            entry.Name = name;
            return true;
        }
    }

    // box filtered, so text and sprites don't just disappear
    private static RgbaImage Thumbnail(RgbaImage source)
    {
        var toReturn = new RgbaImage(source.Width / ThumbnailScale, source.Height / ThumbnailScale);

        for (var y = 0; y < toReturn.Height; y++)
        {
            for (var x = 0; x < toReturn.Width; x++)
            {
                int r = 0, g = 0, b = 0;

                for (var sy = 0; sy < ThumbnailScale; sy++)
                {
                    for (var sx = 0; sx < ThumbnailScale; sx++)
                    {
                        var pixel = source[x * ThumbnailScale + sx, y * ThumbnailScale + sy];
                        r += pixel.R;
                        g += pixel.G;
                        b += pixel.B;
                    }
                }

                const int count = ThumbnailScale * ThumbnailScale;
                toReturn[x, y] = new PixelRgba((byte)(r / count), (byte)(g / count), (byte)(b / count));
            }
        }

        return toReturn;
    }
}

internal class SnapshotEntry
{
    public int Id { get; init; }
    public string Name { get; set; } = "";
    public DateTime Created { get; init; }
    public uint Frame { get; init; }
    public int BeamX { get; init; }
    public int BeamY { get; init; }
    public string Thumbnail { get; init; } = "";
    public byte[] Screen { get; init; } = []; // png of the visible 640x480 display, as drawn when it was taken
    public SavedState State { get; init; } = null!;

    public SnapshotInfo ToInfo() => new()
    {
        Id = Id,
        Name = Name,
        Created = Created.ToString("HH:mm:ss"),
        Frame = Frame,
        BeamX = BeamX,
        BeamY = BeamY,
        Thumbnail = Thumbnail
    };
}
