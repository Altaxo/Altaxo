#region Copyright

/////////////////////////////////////////////////////////////////////////////
//    Altaxo:  a data processing and data plotting program
//    Copyright (C) 2002-2026 Dr. Dirk Lellinger
//
//    This program is free software; you can redistribute it and/or modify
//    it under the terms of the GNU General Public License as published by
//    the Free Software Foundation; either version 2 of the License, or
//    (at your option) any later version.
//
//    This program is distributed in the hope that it will be useful,
//    but WITHOUT ANY WARRANTY; without even the implied warranty of
//    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//    GNU General Public License for more details.
//
//    You should have received a copy of the GNU General Public License
//    along with this program; if not, write to the Free Software
//    Foundation, Inc., 675 Mass Ave, Cambridge, MA 02139, USA.
//
/////////////////////////////////////////////////////////////////////////////

#endregion Copyright

using System;
using System.Collections.Generic;
using System.Linq;

namespace Altaxo.Science.Signals
{
  /// <summary>
  /// Detector to tell segments with constant value from segments with changing value.
  /// </summary>
  public static class StepDetector
  {
    /// <summary>
    /// Finds the starts of plateau, rising, and falling segments in a step-like signal.
    /// </summary>
    /// <remarks>
    /// Slopes are estimated over a window, so segment boundaries are approximate. A window whose endpoints
    /// have equal x values is assigned zero slope. The threshold is relative to the 95th percentile of
    /// absolute slopes; if that percentile is zero, the maximum is used instead. This relative threshold
    /// does not independently estimate noise and may miss small changes in a signal containing much larger
    /// ones. Short runs are merged with matching neighbors, or with the longer neighbor when their types
    /// differ (the preceding neighbor wins ties).
    /// </remarks>
    /// <param name="x">Finite x values sorted in nondecreasing order, not necessarily equidistant.</param>
    /// <param name="y">Finite y values.</param>
    /// <param name="halfWindow">Positive half-window width in points for the local slope; larger values reduce sensitivity to noise but blur edges.</param>
    /// <param name="slopeFraction">Fraction of the reference absolute slope used as the threshold, greater than zero and at most one.</param>
    /// <param name="minSegmentLength">Minimum segment length in points; shorter runs are merged with their neighbors where possible.</param>
    /// <returns>Segment starts in ascending index order, with slope signs of 0 for plateaus, 1 for rises, and -1 for falls. An empty input returns an empty list.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="x"/> or <paramref name="y"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the arrays have different lengths, contain nonfinite values, or produce a nonfinite slope.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when an algorithm parameter is outside its valid range or <paramref name="x"/> is not sorted in ascending order.</exception>
    public static List<(int start, int slopeSign)> FindStepStartIndices(
        double[] x, double[] y,
        int halfWindow = 3,
        double slopeFraction = 0.15,
        int minSegmentLength = 5)
    {
      if (x == null) throw new ArgumentNullException(nameof(x));
      if (y == null) throw new ArgumentNullException(nameof(y));
      if (x.Length != y.Length) throw new ArgumentException("x and y must have the same length.", nameof(y));

      if (halfWindow < 1)
        throw new ArgumentOutOfRangeException(nameof(halfWindow), "The half-window width must be at least 1.");
      if (double.IsNaN(slopeFraction) || double.IsInfinity(slopeFraction) || slopeFraction <= 0 || slopeFraction > 1)
        throw new ArgumentOutOfRangeException(nameof(slopeFraction), "The slope fraction must be greater than 0 and at most 1.");
      if (minSegmentLength < 1)
        throw new ArgumentOutOfRangeException(nameof(minSegmentLength), "The minimum segment length must be at least 1.");

      for (int i = 0; i < x.Length; i++)
      {
        if (double.IsNaN(x[i]) || double.IsInfinity(x[i]))
          throw new ArgumentException("x values must be finite.", nameof(x));
        if (double.IsNaN(y[i]) || double.IsInfinity(y[i]))
          throw new ArgumentException("y values must be finite.", nameof(y));
        if (i > 0 && x[i] < x[i - 1])
          throw new ArgumentOutOfRangeException(nameof(x), "x values must be sorted in ascending order.");
      }

      int n = x.Length;
      var result = new List<(int start, int slopeSign)>();
      if (n == 0) return result;

      var slope = new double[n];
      for (int i = 0; i < n; i++)
      {
        int i0 = halfWindow > i ? 0 : i - halfWindow;
        int i1 = halfWindow > n - 1 - i ? n - 1 : i + halfWindow;
        double dx = x[i1] - x[i0];
        double dy = y[i1] - y[i0];
        if (double.IsInfinity(dx) || double.IsInfinity(dy))
          throw new ArgumentException("The differences between window endpoints must be finite.");
        slope[i] = dx != 0 ? dy / dx : 0;
        if (double.IsInfinity(slope[i]))
          throw new ArgumentException("The slope between window endpoints must be finite.");
      }

      var sorted = slope.Select(Math.Abs).OrderBy(s => s).ToArray();
      double refSlope = sorted[(int)Math.Floor(0.95 * (n - 1))];
      if (refSlope == 0)
        refSlope = sorted[n - 1];
      double threshold = slopeFraction * refSlope;

      var runs = new List<(int Start, int Length, int Direction)>();
      for (int i = 0; i < n; i++)
      {
        int direction = slope[i] != 0 && Math.Abs(slope[i]) >= threshold ? Math.Sign(slope[i]) : 0;
        if (runs.Count > 0 && runs[^1].Direction == direction)
          runs[^1] = (runs[^1].Start, runs[^1].Length + 1, direction);
        else
          runs.Add((i, 1, direction));
      }

      // 4. Merge segments that are too short (always the shortest one first)
      while (runs.Count > 1)
      {
        int k = -1, minLen = int.MaxValue;
        for (int j = 0; j < runs.Count; j++)
          if (runs[j].Length < minSegmentLength && runs[j].Length < minLen)
          { k = j; minLen = runs[j].Length; }
        if (k < 0) break;

        if (k > 0 && k < runs.Count - 1 && runs[k - 1].Direction == runs[k + 1].Direction)
        {
          int len = runs[k - 1].Length + runs[k].Length + runs[k + 1].Length;
          runs[k - 1] = (runs[k - 1].Start, len, runs[k - 1].Direction);
          runs.RemoveRange(k, 2);
        }
        else if (k == runs.Count - 1 || (k > 0 && runs[k - 1].Length >= runs[k + 1].Length))
        {
          runs[k - 1] = (runs[k - 1].Start, runs[k - 1].Length + runs[k].Length, runs[k - 1].Direction);
          runs.RemoveAt(k);
        }
        else
        {
          runs[k + 1] = (runs[k].Start, runs[k].Length + runs[k + 1].Length, runs[k + 1].Direction);
          runs.RemoveAt(k);
        }
      }

      foreach (var r in runs)
        result.Add((r.Start, r.Direction));

      return result;
    }
  }
}
