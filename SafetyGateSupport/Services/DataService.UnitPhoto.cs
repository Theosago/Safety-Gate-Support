using System.IO;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

public partial class DataService
{
    /// <summary>
    /// Copies a new identification photo into the library and records it on the unit straight away
    /// (no separate Save unit step). Works the same for a whole asset and a numbered unit. The previous
    /// photo is archived. Only the unit's photo changes; everything else in the unit record is re-read
    /// from the shared library, so coworkers' changes are kept.
    /// </summary>
    public string SaveIdentificationPhoto(string unitId, string sourceFile)
    {
        if (!IsReady) throw new InvalidOperationException("Connect the shared library first.");
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("The photo file could not be found.", sourceFile);
        using var lease = AcquireAssetWriteLock();
        var gates = LoadGates();
        var units = LoadSystems(gates);
        var unit = units.FirstOrDefault(u => u.Id.Equals(unitId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("This unit is no longer in the shared library. Reload and try again.");
        SetIdentificationPhoto(unit, sourceFile);
        SaveSystems(units);
        return unit.PrimaryPhoto;
    }
}
