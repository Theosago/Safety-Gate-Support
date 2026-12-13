using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

public partial class DataService
{
    /// <summary>
    /// Marks an asset as having no electrical print (or clears the mark). It applies to every unit of the
    /// asset and only changes how a missing drawing is reported; drawings can still be uploaded later.
    /// </summary>
    public SafetyGate SetAssetNoPrint(string gateId, bool noPrint)
    {
        if (!IsReady) throw new InvalidOperationException("Connect the shared library first.");
        using var lease = AcquireAssetWriteLock();
        var gates = LoadGates();
        var gate = gates.FirstOrDefault(g => g.Id.Equals(gateId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("This asset is no longer in the shared library. Reload and try again.");
        if (gate.NoPrint == noPrint) return gate;
        gate.NoPrint = noPrint;
        SaveGates(gates);
        LogAudit(noPrint ? "Asset marked as having no print" : "Asset no longer marked as having no print", gate.Id, details: gate.Display);
        return gate;
    }
}
