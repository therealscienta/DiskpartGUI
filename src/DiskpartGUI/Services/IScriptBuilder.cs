namespace DiskpartGUI.Services;

public interface IScriptBuilder
{
    IScriptBuilder SelectDisk(int diskNumber);
    IScriptBuilder SelectPartition(int partitionNumber);
    IScriptBuilder CreatePartitionPrimary(long? sizeMb = null, long? offsetKb = null);
    IScriptBuilder FormatPartition(string filesystem, string label, bool quick = true);
    IScriptBuilder AssignLetter();
    IScriptBuilder DeletePartition(bool overrideProtected = false);
    IScriptBuilder ShrinkDesired(long mb);
    IScriptBuilder ShrinkQueryMax();
    IScriptBuilder ExtendSize(long? sizeMb = null);
    IScriptBuilder Rescan();
    IScriptBuilder Clean();
    IScriptBuilder ConvertGpt();
    string Build();
}
