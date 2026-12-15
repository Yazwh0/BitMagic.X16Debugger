namespace BitMagic.X16Debugger;

/// <summary>
/// The kernal file calls seen by the debugger, so a LOAD can be matched to the file named by the SETNAM before it.
/// </summary>
internal class KernalFileState
{
    /// <summary>
    /// The filename as passed to SETNAM.
    /// </summary>
    public string SetNam { get; set; } = "";

    /// <summary>
    /// The SETNAM filename resolved against the DOS current directory, eg '/GAME/LEVEL1.PRG'.
    /// </summary>
    public string Path { get; set; } = "";

    public bool FileExists { get; set; }

    /// <summary>
    /// Under 2 bytes, so there is no header and nothing to load.
    /// </summary>
    public bool FileTooShort { get; set; }

    /// <summary>
    /// The load address from the file's header.
    /// </summary>
    public int HeaderAddress { get; set; }

    public int LogicalFile { get; set; }
    public int Device { get; set; }
    public int SecondaryAddress { get; set; }

    /// <summary>
    /// Where a LOAD of this file puts it, and how many bytes: secondary address 0 and 2 load to the address
    /// in X/Y, anything else to the header's; all but 2 (a headerless load, of the whole file) skip the 2 byte header.
    /// </summary>
    public (int Address, int Length, bool HasHeader) LoadTarget(int x, int y, long fileLength)
    {
        var hasHeader = SecondaryAddress != 2;
        var address = SecondaryAddress == 0 || SecondaryAddress == 2 ? x + (y << 8) : HeaderAddress;
        var length = (int)Math.Max(0, fileLength - (hasHeader ? 2 : 0));
        return (address, length, hasHeader);
    }
}
