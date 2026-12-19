using DemoApp;

int[] offsets = [3, -12, 40, 71, -5, 150, 8, 22];
Console.WriteLine($"notes={offsets.Length} score={ScoreCalculator.Score(offsets)}");
