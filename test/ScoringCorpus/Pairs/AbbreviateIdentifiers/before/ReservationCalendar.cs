namespace ScoringCorpus.AbbreviateIdentifiers.Before;

public sealed class ReservationCalendar
{
    private readonly Dictionary<int, HashSet<int>> _reservedNightsByCampsite = new();

    public void ReserveNight(int campsiteNumber, int nightNumber)
    {
        if (!_reservedNightsByCampsite.TryGetValue(campsiteNumber, out var reservedNights))
            _reservedNightsByCampsite[campsiteNumber] = reservedNights = new HashSet<int>();
        reservedNights.Add(nightNumber);
    }

    public bool IsNightAvailable(int campsiteNumber, int nightNumber)
        => !_reservedNightsByCampsite.TryGetValue(campsiteNumber, out var reservedNights)
           || !reservedNights.Contains(nightNumber);

    public int CountReservedNights(int campsiteNumber)
        => _reservedNightsByCampsite.TryGetValue(campsiteNumber, out var reservedNights) ? reservedNights.Count : 0;
}
