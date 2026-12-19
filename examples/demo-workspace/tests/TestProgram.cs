using DemoApp;

// 最小测试程序：每个检查失败计一次，退出码 = 失败数。不依赖任何外部测试框架。
int failed = 0, total = 0;
void Check(string name, bool ok)
{
    total++;
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}

Check("perfect inside window", ScoreCalculator.Judge(ScoreCalculator.PerfectWindowMs) == Judgement.Perfect);
Check("great just outside perfect", ScoreCalculator.Judge(ScoreCalculator.PerfectWindowMs + 1) == Judgement.Great);
Check("negative offsets are symmetric", ScoreCalculator.Judge(-50) == ScoreCalculator.Judge(50));
Check("miss beyond good window", ScoreCalculator.Judge(ScoreCalculator.GoodWindowMs + 1) == Judgement.Miss);
Check("empty chart scores zero", ScoreCalculator.Score([]) == 0);
Check("miss resets combo", ScoreCalculator.Score([0, 500, 0]) == 1000 + 2 + 0 + 1000 + 2);
Check("combo bonus is capped", ScoreCalculator.Score(Enumerable.Repeat(0, 60)) == 60 * 1000 + Enumerable.Range(1, 60).Sum(c => Math.Min(c, 50) * 2));

Console.WriteLine(failed == 0 ? $"ALL {total} TESTS PASSED" : $"{failed} OF {total} TESTS FAILED");
return failed;
