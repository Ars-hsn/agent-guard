import unittest

import chart_stats


class ChartStatsTests(unittest.TestCase):
    def test_density_counts_notes_in_window(self):
        self.assertEqual(chart_stats.density([0, 100, 200, 2000]), 3)

    def test_density_empty(self):
        self.assertEqual(chart_stats.density([]), 0)

    def test_density_rejects_bad_window(self):
        with self.assertRaises(ValueError):
            chart_stats.density([0], 0)

    def test_bpm(self):
        self.assertEqual(chart_stats.bpm_from_interval(500), 120.0)


if __name__ == "__main__":
    unittest.main()
