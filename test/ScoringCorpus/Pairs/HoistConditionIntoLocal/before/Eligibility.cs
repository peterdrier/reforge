namespace ScoringCorpus.HoistConditionIntoLocal.Before;

public sealed class Eligibility
{
    public string Classify(int age, int income, int visits, bool member, bool student)
    {
        if (age >= 18 && income > 1000 || member)
        {
            if (visits > 10 && !student || age > 65) return "gold";
            return "silver";
        }
        if (student && age < 26 || visits > 20 && income > 500) return "student";
        return "basic";
    }
}
