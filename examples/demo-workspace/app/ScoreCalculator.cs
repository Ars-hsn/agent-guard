namespace DemoApp;

public enum Judgement { Perfect, Great, Good, Miss }

/// <summary>节奏游戏计分器（演示用）。</summary>
public static class ScoreCalculator
{
    public const int PerfectWindowMs = 33;
    public const int GreatWindowMs = 66;
    public const int GoodWindowMs = 100;

    public static Judgement Judge(int offsetMs)
    {
        int abs = Math.Abs(offsetMs);
        if (abs <= PerfectWindowMs) return Judgement.Perfect;
        if (abs <= GreatWindowMs) return Judgement.Great;
        if (abs <= GoodWindowMs) return Judgement.Good;
        return Judgement.Miss;
    }

    public static int Score(IEnumerable<int> offsetsMs)
    {
        int score = 0, combo = 0;
        foreach (int offset in offsetsMs)
        {
            var j = Judge(offset);
            combo = j == Judgement.Miss ? 0 : combo + 1;
            score += j switch { Judgement.Perfect => 1000, Judgement.Great => 700, Judgement.Good => 300, _ => 0 } + Math.Min(combo, 50) * 2;
        }
        return score;
    }
}
