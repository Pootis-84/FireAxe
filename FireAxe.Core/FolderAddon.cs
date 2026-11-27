using System;

namespace FireAxe;

/// <summary>
/// An addon stored as a folder of loose files instead of a VPK. The Source engine mounts such a
/// folder when it sits directly under <c>&lt;game&gt;/custom</c>, so it is a first-class addon
/// shape for every game except Left 4 Dead 2, whose <c>addonlist.txt</c> only understands VPKs.
/// </summary>
public class FolderAddon : AddonNode
{
    protected FolderAddon()
    {

    }

    public override Type SaveType => typeof(FolderAddonSave);

    public override bool RequireFile => true;

    public override bool IsDirectory => true;

    protected override long? GetFileSize()
    {
        string path = FullFilePath;

        try
        {
            if (!Directory.Exists(path))
            {
                return null;
            }
            long size = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                size += new FileInfo(file).Length;
            }
            return size;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Exception occurred during FolderAddon.GetFileSize.");
        }

        return null;
    }
}
