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
using System.Linq;
using Xunit;

namespace Altaxo.Science.Signals
{
  public class StepDetectorTests
  {
    [Fact]
    public void DetectsPlateausRisesAndFalls()
    {
      var y = new double[] { 0, 0, 0, 1, 2, 3, 3, 3, 3, 2, 1, 0, 0, 0, 0 };
      var x = Enumerable.Range(0, y.Length).Select(i => (double)i).ToArray();

      var result = StepDetector.FindStepStartIndices(x, y, halfWindow: 1, minSegmentLength: 1);

      Assert.Equal(new[] { (0, 0), (2, 1), (6, 0), (8, -1), (12, 0) }, result);
    }

    [Fact]
    public void SmallPlateauNoiseDoesNotHideRisesOrFalls()
    {
      var y = new double[] { 0, 0.01, 0, 1, 2, 3, 3.01, 3, 3.01, 2, 1, 0, 0.01, 0, 0.01 };
      var x = Enumerable.Range(0, y.Length).Select(i => (double)i).ToArray();

      var result = StepDetector.FindStepStartIndices(x, y, halfWindow: 1, minSegmentLength: 1);

      Assert.Equal(new[] { (0, 0), (2, 1), (6, 0), (8, -1), (12, 0) }, result);
    }

    [Fact]
    public void DetectsFallWithUnevenlySpacedCoordinates()
    {
      var result = StepDetector.FindStepStartIndices(
        new double[] { 0, 1, 3, 6, 10 }, new double[] { 10, 10, 8, 5, 5 }, halfWindow: 1, minSegmentLength: 1);

      Assert.Equal(new[] { (0, 0), (1, -1), (4, 0) }, result);
    }

    [Fact]
    public void DetectsAdjacentOppositeDirections()
    {
      var result = StepDetector.FindStepStartIndices(
        new double[] { 0, 1, 2, 3, 4, 5 }, new double[] { 0, 1, 4, 3, 2, 1 }, halfWindow: 1, minSegmentLength: 1);

      Assert.Equal(new[] { (0, 1), (3, -1) }, result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void DetectsMonotonicSignalsAtFullThreshold(int direction)
    {
      var x = new double[] { 0, 1, 2, 3 };
      var y = x.Select(value => direction * value).ToArray();

      var result = StepDetector.FindStepStartIndices(x, y, halfWindow: 1, slopeFraction: 1, minSegmentLength: 1);

      Assert.Equal(new[] { (0, direction) }, result);
    }

    [Fact]
    public void ConstantAndShortSignalsHavePlateauStarts()
    {
      var empty = StepDetector.FindStepStartIndices(Array.Empty<double>(), Array.Empty<double>());
      var single = StepDetector.FindStepStartIndices(new double[] { 1 }, new double[] { 2 });
      var constant = StepDetector.FindStepStartIndices(new double[] { 0, 1, 2 }, new double[] { 4, 4, 4 });

      Assert.Empty(empty);
      Assert.Equal(new[] { (0, 0) }, single);
      Assert.Equal(new[] { (0, 0) }, constant);
    }

    [Fact]
    public void DetectsSparseFallWhenPercentileIsZero()
    {
      var x = Enumerable.Range(0, 101).Select(i => (double)i).ToArray();
      var y = x.Select(value => value < 50 ? 1d : 0d).ToArray();

      var result = StepDetector.FindStepStartIndices(x, y, halfWindow: 1, minSegmentLength: 1);

      Assert.Equal(new[] { (0, 0), (49, -1), (51, 0) }, result);
    }

    [Fact]
    public void ShortRunBetweenDifferentDirectionsMergesWithLongerNeighbor()
    {
      var x = new double[] { 0, 1, 2, 3, 4, 5 };
      var y = new double[] { 0, 1, 2, 1, 0, -1 };

      var result = StepDetector.FindStepStartIndices(x, y, halfWindow: 1, minSegmentLength: 2);

      Assert.Equal(new[] { (0, 1), (2, -1) }, result);
    }

    [Fact]
    public void ShortRunBetweenEqualLengthDifferentDirectionsMergesWithPrevious()
    {
      var result = StepDetector.FindStepStartIndices(
        new double[] { 0, 1, 2, 3, 4 }, new double[] { 0, 1, 2, 1, 0 }, halfWindow: 1, minSegmentLength: 2);

      Assert.Equal(new[] { (0, 1), (3, -1) }, result);
    }

    [Fact]
    public void ShortRunBetweenMatchingDirectionsIsMerged()
    {
      var x = Enumerable.Range(0, 7).Select(i => (double)i).ToArray();
      var y = new double[] { 0, 1, 2, 2, 2, 3, 4 };

      var result = StepDetector.FindStepStartIndices(x, y, halfWindow: 1, minSegmentLength: 2);

      Assert.Equal(new[] { (0, 1) }, result);
    }

    [Fact]
    public void LargeWindowDoesNotOverflowIndexArithmetic()
    {
      var result = StepDetector.FindStepStartIndices(new double[] { 0, 1, 2 }, new double[] { 2, 1, 0 }, halfWindow: int.MaxValue);

      Assert.Equal(new[] { (0, -1) }, result);
    }

    [Fact]
    public void RejectsInvalidInputs()
    {
      var x = new double[] { 0, 1 };
      var y = new double[] { 0, 1 };
      Assert.Equal("x", Assert.Throws<ArgumentNullException>(() => StepDetector.FindStepStartIndices(null!, y)).ParamName);
      Assert.Equal("y", Assert.Throws<ArgumentNullException>(() => StepDetector.FindStepStartIndices(x, null!)).ParamName);
      Assert.Throws<ArgumentException>(() => StepDetector.FindStepStartIndices(x, new double[] { 0 }));
      Assert.Throws<ArgumentException>(() => StepDetector.FindStepStartIndices(new double[] { 0, double.NaN }, y));
      Assert.Throws<ArgumentException>(() => StepDetector.FindStepStartIndices(x, new double[] { 0, double.PositiveInfinity }));
      Assert.Throws<ArgumentOutOfRangeException>(() => StepDetector.FindStepStartIndices(new double[] { 1, 0 }, y));
      Assert.Throws<ArgumentOutOfRangeException>(() => StepDetector.FindStepStartIndices(x, y, halfWindow: 0));
      Assert.Throws<ArgumentOutOfRangeException>(() => StepDetector.FindStepStartIndices(x, y, slopeFraction: double.NaN));
      Assert.Throws<ArgumentOutOfRangeException>(() => StepDetector.FindStepStartIndices(x, y, slopeFraction: 0));
      Assert.Throws<ArgumentOutOfRangeException>(() => StepDetector.FindStepStartIndices(x, y, slopeFraction: 1.1));
      Assert.Throws<ArgumentOutOfRangeException>(() => StepDetector.FindStepStartIndices(x, y, minSegmentLength: 0));
      Assert.Throws<ArgumentException>(() => StepDetector.FindStepStartIndices(new double[] { -double.MaxValue, double.MaxValue }, y));
    }
  }
}
