using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fray.Core.Randomness;

/// <summary>Source of scheduling randomness; recordable for deterministic replay.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ControlledRandom), "controlled")]
public interface IRandomness
{
    /// <summary>A non-negative pseudo-random integer.</summary>
    int NextInt();

    double NextDouble();

    double NextDouble(double origin, double bound);
}

/// <summary>
/// Records every random value it produces so an execution can be replayed
/// exactly. When pre-populated (from a recording), values are returned in
/// order before any new ones are generated.
///
/// Mirrors <c>org.pastalab.fray.core.randomness.ControlledRandom</c>.
/// </summary>
public sealed class ControlledRandom : IRandomness
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [JsonIgnore] private readonly Random _random;
    [JsonIgnore] private int _integerIndex;
    [JsonIgnore] private int _doubleIndex;
    [JsonIgnore] private int _observationIndex;
    [JsonIgnore] private int _absenceIndex;

    public List<int> Integers { get; init; } = new();
    public List<double> Doubles { get; init; } = new();

    /// <summary>Null in the reports of older versions.</summary>
    public ClockStart? Start { get; set; }

    /// <summary>After how many steps time passed next to threads that worked. Null in the reports of older versions.</summary>
    public StepLimits? Limits { get; set; }

    /// <summary>
    /// Whether something had already happened that takes real time, whenever that mattered. Nobody
    /// can choose it, but a replay can wait for the same.
    /// </summary>
    public List<bool> Observations { get; init; } = new();

    /// <summary>When others have gone on without a thread (see <see cref="Core.Absences"/>).</summary>
    public List<Absent> Absences { get; init; } = new();

    /// <summary>Null if nothing is recorded for the turn that begins with this decision.</summary>
    internal Absent? FindAbsence(int decision)
    {
        while (_absenceIndex < Absences.Count && Absences[_absenceIndex].Decision < decision)
        {
            _absenceIndex++;
        }
        return _absenceIndex < Absences.Count && Absences[_absenceIndex].Decision == decision ? Absences[_absenceIndex] : null;
    }

    internal void OnAbsence(Absent absence)
    {
        if (FindAbsence(absence.Decision) == null)
        {
            Absences.Insert(_absenceIndex, absence);
        }
        _absenceIndex++;
    }

    /// <summary>Null if there is no recorded one, so that it takes a look at what happens now.</summary>
    internal bool? NextObservation() =>
        _observationIndex < Observations.Count ? Observations[_observationIndex++] : null;

    internal void Observe(bool observation)
    {
        Observations.Add(observation);
        _observationIndex++;
    }

    public ControlledRandom() : this(new Random()) { }

    public ControlledRandom(Random random) => _random = random;

    public ControlledRandom(int seed) : this(new Random(seed)) { }

    public int NextInt()
    {
        if (_integerIndex >= Integers.Count)
        {
            var value = _random.Next(int.MaxValue);
            Integers.Add(value);
            _integerIndex += 1;
            return value;
        }
        return Integers[_integerIndex++];
    }

    public double NextDouble()
    {
        if (_doubleIndex >= Doubles.Count)
        {
            var value = _random.NextDouble();
            Doubles.Add(value);
            _doubleIndex += 1;
            return value;
        }
        return Doubles[_doubleIndex++];
    }

    public double NextDouble(double origin, double bound)
    {
        if (_doubleIndex >= Doubles.Count)
        {
            var value = origin + _random.NextDouble() * (bound - origin);
            Doubles.Add(value);
            _doubleIndex += 1;
            return value;
        }
        return Doubles[_doubleIndex++];
    }

    /// <summary>Snapshot of all values produced so far, for saving to a report.</summary>
    public ControlledRandom Snapshot() => new(new Random())
    {
        Integers = new List<int>(Integers),
        Doubles = new List<double>(Doubles),
        Observations = new List<bool>(Observations),
        Absences = new List<Absent>(Absences),
        Start = Start,
        Limits = Limits,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static ControlledRandom FromJson(string json) =>
        JsonSerializer.Deserialize<ControlledRandom>(json)
        ?? throw new FrayInternalException("Failed to deserialize ControlledRandom.");
}

/// <summary>Others have gone on without a thread, although it was its turn, because it waited for something without Fray.</summary>
/// <param name="Decision">Which decision of Fray had chosen the thread.</param>
/// <param name="Visits">How often its code had got to Fray since then.</param>
public sealed record Absent(int Decision, int Visits);
