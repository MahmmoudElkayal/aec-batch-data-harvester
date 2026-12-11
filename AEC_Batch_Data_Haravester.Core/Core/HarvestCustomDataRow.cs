namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>
    /// One typed entry from an entity's <c>XData</c> (<c>ResultBuffer</c>) or
    /// <c>ExtensionDictionary</c> <c>Xrecord</c>, emitted when <c>AEC_HARVEST_XDATA=1</c>
    /// (or configured via <see cref="HarvestConfig"/>).
    /// </summary>
    public sealed record HarvestCustomDataRow(
        string Drawing,
        string EntityHandle,
        string Container,
        string Source,
        string AppOrDict,
        int Index,
        int DxfCode,
        string Value);
}
