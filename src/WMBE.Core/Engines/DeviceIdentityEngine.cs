using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Resolves which catalogued Lumia model a connected device is, from whatever identity evidence is
/// available. Pure decision logic (no I/O) so it is fully unit-testable and deterministic.
///
/// Grounding (see the investigation notes): WOA Deployer identifies the model by <b>user selection</b>
/// of the Talkman (950) / Cityman (950 XL) deployment script — it does not auto-distinguish the two
/// from USB, because the models share USB descriptors. WPinternals identifies the model
/// authoritatively by reading the <b>product (RM-) code</b> from the phone in flash/label mode. This
/// engine implements both: it auto-identifies from a product code / codename / SoC-platform readout
/// when one is available (High/Medium confidence), and otherwise returns the candidate set for the
/// user to confirm. It never fabricates a model from a shared USB descriptor.
/// </summary>
public static class DeviceIdentityEngine
{
    /// <summary>Identifies the model from a single product/RM code (e.g. "RM-1085"). The strongest signal.</summary>
    public static ModelIdentification FromProductCode(string? productCode)
    {
        var model = LumiaModelCatalog.ByProductCode(productCode);
        if (model is null)
        {
            return new ModelIdentification
            {
                Confidence = ModelMatchConfidence.None,
                Reasons = new[] { $"Product code “{productCode}” does not match any catalogued Lumia model." },
                Candidates = LumiaModelCatalog.All
            };
        }
        return new ModelIdentification
        {
            Model = model,
            Confidence = ModelMatchConfidence.High,
            Reasons = new[] { $"Product code “{productCode}” matches {model.FriendlyName} ({model.Codename})." },
            Candidates = new[] { model }
        };
    }

    /// <summary>Identifies the model from an engineering codename (Talkman/Cityman).</summary>
    public static ModelIdentification FromCodename(string? codename)
    {
        var model = LumiaModelCatalog.ByCodename(codename);
        if (model is null)
        {
            return new ModelIdentification
            {
                Confidence = ModelMatchConfidence.None,
                Reasons = new[] { $"Codename “{codename}” does not match any catalogued Lumia model." },
                Candidates = LumiaModelCatalog.All
            };
        }
        return new ModelIdentification
        {
            Model = model,
            Confidence = ModelMatchConfidence.Medium,
            Reasons = new[] { $"Codename “{codename}” matches {model.FriendlyName}." },
            Candidates = new[] { model }
        };
    }

    /// <summary>Records an explicit user model selection as authoritative (Confirmed).</summary>
    public static ModelIdentification FromUserSelection(LumiaModelId id)
    {
        var model = LumiaModelCatalog.ById(id);
        if (model is null)
        {
            return new ModelIdentification
            {
                Confidence = ModelMatchConfidence.None,
                Reasons = new[] { "No model selected." },
                Candidates = LumiaModelCatalog.All
            };
        }
        return new ModelIdentification
        {
            Model = model,
            Confidence = ModelMatchConfidence.Confirmed,
            Reasons = new[] { $"{model.FriendlyName} confirmed by user selection." },
            Candidates = new[] { model }
        };
    }

    /// <summary>
    /// Combines all available evidence into a single best identification. Evidence is weighed by
    /// reliability: a user selection is authoritative; a product code is next; then codename / SoC
    /// platform; a USB descriptor only narrows the vendor and never resolves 950 vs 950 XL on its own.
    /// Conflicting strong signals lower the confidence and surface both candidates rather than guessing.
    /// </summary>
    public static ModelIdentification Identify(IEnumerable<ModelEvidence> evidence)
    {
        var items = evidence?.Where(e => !string.IsNullOrWhiteSpace(e.Value)).ToList() ?? new List<ModelEvidence>();
        var reasons = new List<string>();

        // 1. User selection wins outright.
        var user = items.FirstOrDefault(e => e.Kind == ModelEvidenceKind.UserSelection);
        if (user is not null)
        {
            var byName = LumiaModelCatalog.All.FirstOrDefault(m =>
                LumiaModelCatalog.Normalize(m.FriendlyName).Contains(LumiaModelCatalog.Normalize(user.Value))
                || LumiaModelCatalog.Normalize(m.Codename) == LumiaModelCatalog.Normalize(user.Value)
                || m.Id.ToString().Equals(user.Value, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
                return new ModelIdentification
                {
                    Model = byName,
                    Confidence = ModelMatchConfidence.Confirmed,
                    Reasons = new[] { $"{byName.FriendlyName} confirmed by user selection." },
                    Candidates = new[] { byName }
                };
        }

        // 2. Collect strong auto-signals.
        LumiaModelDescriptor? MatchFirst(ModelEvidenceKind kind, Func<string, LumiaModelDescriptor?> f, string label)
        {
            foreach (var e in items.Where(e => e.Kind == kind))
            {
                var m = f(e.Value);
                if (m is not null) { reasons.Add($"{label} “{e.Value}” → {m.FriendlyName}."); return m; }
            }
            return null;
        }

        var byCode = MatchFirst(ModelEvidenceKind.ProductCode, LumiaModelCatalog.ByProductCode, "Product code");
        var byCodename = MatchFirst(ModelEvidenceKind.Codename, LumiaModelCatalog.ByCodename, "Codename");
        var bySoc = MatchFirst(ModelEvidenceKind.SocPlatform, LumiaModelCatalog.BySocPlatform, "SoC platform");

        var strong = new[] { byCode, byCodename, bySoc }.Where(m => m is not null).Select(m => m!).ToList();
        var distinct = strong.Select(m => m.Id).Distinct().ToList();

        if (distinct.Count == 1)
        {
            var model = strong.First(m => m.Id == distinct[0]);
            // Product code = High; codename/SoC alone = Medium.
            var confidence = byCode is not null ? ModelMatchConfidence.High : ModelMatchConfidence.Medium;
            return new ModelIdentification
            {
                Model = model,
                Confidence = confidence,
                Reasons = reasons,
                Candidates = new[] { model }
            };
        }

        if (distinct.Count > 1)
        {
            // Conflicting strong evidence — do not guess; prefer the product code if present, but flag it.
            reasons.Add("Evidence points to more than one model; a product-code reading is preferred when present.");
            if (byCode is not null)
                return new ModelIdentification
                {
                    Model = byCode,
                    Confidence = ModelMatchConfidence.Medium,
                    Reasons = reasons,
                    Candidates = strong.DistinctBy(m => m.Id).ToList()
                };
            return new ModelIdentification
            {
                Confidence = ModelMatchConfidence.Low,
                Reasons = reasons,
                Candidates = strong.DistinctBy(m => m.Id).ToList()
            };
        }

        // 3. Only a USB descriptor (or nothing). Cannot resolve 950 vs 950 XL — offer candidates honestly.
        var usb = items.FirstOrDefault(e => e.Kind == ModelEvidenceKind.UsbDescriptor);
        if (usb is not null)
            reasons.Add("USB descriptor identifies the vendor only; Lumia 950 and 950 XL share USB IDs, so the model cannot be read from USB. Confirm the model manually.");
        else
            reasons.Add("No model-identifying evidence available. Read the product code in flash mode (not yet implemented) or select the model manually.");

        return new ModelIdentification
        {
            Confidence = ModelMatchConfidence.None,
            Reasons = reasons,
            Candidates = LumiaModelCatalog.All
        };
    }
}
