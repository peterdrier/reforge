namespace ScoringCorpus.HoistConditionIntoLocal.After;

public sealed class Eligibility
{
    public string Classify(int age, int income, int visits, bool member, bool student)
    {
        bool established = age >= 18 && income > 1000 || member;
        bool loyal = visits > 10 && !student || age > 65;
        bool young = student && age < 26 || visits > 20 && income > 500;
        if (established)
        {
            if (loyal) return "gold";
            return "silver";
        }
        if (young) return "student";
        return "basic";
    }
}
