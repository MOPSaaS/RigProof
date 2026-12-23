using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>Battery wear and charging state. The single most important check on a used laptop.</summary>
public sealed class BatteryTest : IHealthTest
{
    public string Id => "battery";
    public string Title => "Battery";
    public int Weight => 2;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Reading battery health");

        var present = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_Battery");
        var design = Wmi.Query(Wmi.RootWmi, "SELECT * FROM BatteryStaticData").FirstOrDefault();
        var full = Wmi.Query(Wmi.RootWmi, "SELECT * FROM BatteryFullChargedCapacity").FirstOrDefault();
        var cycles = Wmi.Query(Wmi.RootWmi, "SELECT * FROM BatteryCycleCount").FirstOrDefault();
        var status = Wmi.Query(Wmi.RootWmi, "SELECT * FROM BatteryStatus").FirstOrDefault();

        if (present.Count == 0 && design is null)
        {
            if (ctx.Machine.IsLaptop)
            {
                result.AddFinding(
                    Severity.Warning,
                    "No battery detected in a laptop",
                    "Windows does not see a battery. It may be missing, dead, or disconnected.",
                    "A laptop that only runs on the charger is a laptop with a dead battery. Budget for a replacement.");
                result.Summary = "No battery found.";
            }
            else
            {
                result.Status = ComponentStatus.NotPresent;
                result.Summary = "No battery (desktop).";
            }

            return Task.CompletedTask;
        }

        var designMwh = design?.Long("DesignedCapacity") ?? 0;
        var fullMwh = full?.Long("FullChargedCapacity") ?? 0;
        var chemistry = present.FirstOrDefault()?.Long("Chemistry") ?? 0;
        var name = present.FirstOrDefault()?.Str("Name") ?? string.Empty;
        var maker = design?.Str("ManufactureName") ?? string.Empty;
        var level = present.FirstOrDefault()?.Long("EstimatedChargeRemaining", -1) ?? -1;

        if (!string.IsNullOrWhiteSpace(maker) || !string.IsNullOrWhiteSpace(name))
        {
            result.AddMetric("Battery", $"{maker} {name}".Trim());
        }

        if (chemistry > 0)
        {
            result.AddMetric("Chemistry", chemistry switch { 3 => "Lead acid", 4 => "Nickel cadmium", 5 => "Nickel metal hydride", 6 => "Lithium-ion", 8 => "Lithium polymer", _ => "Other" });
        }

        if (level >= 0)
        {
            result.AddMetric("Charge now", $"{level}%");
        }

        double? healthPct = null;
        if (designMwh > 0 && fullMwh > 0)
        {
            healthPct = 100.0 * fullMwh / designMwh;
            result.AddMetric("Design capacity", $"{designMwh / 1000.0:0.0} Wh");
            result.AddMetric("Full-charge capacity now", $"{fullMwh / 1000.0:0.0} Wh");
            result.AddMetric("Battery health", $"{healthPct:0}% of original");
        }
        else
        {
            result.AddMetric("Battery health", "Not reported by firmware");
        }

        var cycleCount = cycles?.Long("CycleCount") ?? 0;
        if (cycleCount > 0)
        {
            result.AddMetric("Charge cycles", cycleCount.ToString());
        }

        if (healthPct is { } h)
        {
            if (h < 40)
            {
                result.AddFinding(Severity.Critical, $"Battery is worn out ({h:0}% of original)", "It holds less than 40% of the charge it was built to hold.",
                    "Expect very short runtime. Plan on a replacement battery and negotiate the price down.");
            }
            else if (h < 60)
            {
                result.AddFinding(Severity.Warning, $"Battery is heavily worn ({h:0}% of original)", "Runtime will be roughly half of what a new one gives.",
                    "Fine if it will live on a desk. Otherwise price in a replacement.");
            }
            else if (h < 80)
            {
                result.AddFinding(Severity.Info, $"Battery shows normal wear ({h:0}% of original)", "Noticeably less runtime than new, but still usable.");
            }
            else if (h > 105)
            {
                result.AddFinding(Severity.Warning, "Battery capacity readings look wrong", $"Reported full capacity is {h:0}% of design, which should not happen.",
                    "The battery controller may have been reset or is a non-genuine replacement.");
            }
        }

        if (cycleCount >= 800)
        {
            result.AddFinding(Severity.Warning, $"High battery cycle count ({cycleCount})", "Most laptop batteries are rated for 300 to 1000 full cycles.",
                "It is near the end of its design life.");
        }

        if (status is not null)
        {
            var online = status.Bool("PowerOnline");
            var charging = status.Bool("Charging");
            result.AddMetric("Power source", online ? "AC adapter" : "Battery");
            if (online && !charging && level is >= 0 and < 60)
            {
                result.AddFinding(
                    Severity.Warning,
                    "Plugged in but not charging",
                    $"The charger is connected and the battery is at {level}%, yet it is not charging.",
                    "Could be a charge-limit setting, a faulty charger or port, or a dead battery. Try another charger if you can.");
            }
        }

        result.Summary = healthPct is { } p ? $"{p:0}% health" + (cycleCount > 0 ? $", {cycleCount} cycles" : string.Empty) : "Present, health not reported.";
        return Task.CompletedTask;
    }
}
