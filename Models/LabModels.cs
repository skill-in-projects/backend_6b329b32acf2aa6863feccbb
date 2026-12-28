namespace Backend.Models;

// The three 'known broken build' switches. Each one swaps a faulty behaviour into the sync job.
public record BuildSwitches(bool BrokenA, bool BrokenB, bool BrokenC)
{
    public static readonly BuildSwitches Correct = new(false, false, false);

    public string Label
    {
        get
        {
            var names = new List<string>();
            if (BrokenA) names.Add("A");
            if (BrokenB) names.Add("B");
            if (BrokenC) names.Add("C");
            return names.Count == 0 ? "none" : string.Join(", ", names);
        }
    }
}

// What one pass of the sync job ended with
public record JobResult(string Status, string Message, int Pages, int Calls, int Refreshes, int LastPage);

// One scenario's outcome: pass or fail, with the checks behind it
public record LabResult(
    long? Id,
    int Scenario,
    string Name,
    string Switches,
    bool Passed,
    int DocsExpected,
    int DocsPresent,
    int Missing,
    int Duplicates,
    int Extra,
    int CallsUsed,
    int CallBudget,
    string Status,
    string Details,
    DateTime? CreatedAt);

public record LabScenarioInfo(int Number, string Name, string Description);

public record LabState(BuildSwitches Switches, List<LabScenarioInfo> Scenarios, List<LabResult> Recent);
