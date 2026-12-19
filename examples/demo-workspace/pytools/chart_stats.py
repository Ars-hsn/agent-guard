"""谱面统计（演示用）。"""


def density(note_times_ms, window_ms=1000):
    """每个窗口内的最大音符数。"""
    if window_ms <= 0:
        raise ValueError("window_ms must be positive")
    times = sorted(note_times_ms)
    best, left = 0, 0
    for right, t in enumerate(times):
        while t - times[left] >= window_ms:
            left += 1
        best = max(best, right - left + 1)
    return best


def bpm_from_interval(interval_ms):
    if interval_ms <= 0:
        raise ValueError("interval_ms must be positive")
    return round(60000 / interval_ms, 2)


if __name__ == "__main__":
    sample = [0, 250, 500, 750, 1000, 1100, 1200, 3000]
    print(f"notes={len(sample)} peak_density={density(sample)} bpm={bpm_from_interval(250)}")
