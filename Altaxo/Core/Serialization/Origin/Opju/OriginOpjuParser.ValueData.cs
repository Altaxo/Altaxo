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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Altaxo.Serialization.Origin.Opju
{
  /// <summary>
  /// The part of <see cref="OriginOpjuParser"/> that decodes the cell values out of an already framed value block.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The framing of the block is not the business of this file: <see cref="ReadValueBlock"/> has established the end of
  /// the block already, either from the length the envelope announces or from walking the items. The decoders here rely
  /// on that frame and on the item count the block announces, and they throw whenever the bytes do not supply exactly
  /// the announced number of items.
  /// </para>
  /// <para>
  /// Numeric items are stored in runs. A run is introduced by a control value: an even control value announces a run of
  /// equal values, which holds half as many values as the control value and stores the value once; an odd control value
  /// announces a run of different values, which holds <c>control / 2 + 1</c> values and stores every one of them.
  /// </para>
  /// </remarks>
  public partial class OriginOpjuParser
  {
    /// <summary>The double Origin writes into a cell that is blank.</summary>
    const double BlankDouble = -1.23456789E-300;

    /// <summary>
    /// Decodes the cell values of a value block.
    /// </summary>
    /// <param name="record">The value block whose items are decoded.</param>
    /// <param name="stringPool">The string pool that stands behind the block, or empty when the column has none.</param>
    /// <returns>The decoded values, one per item of the block. Blocks whose encoding is not decoded yet yield an
    /// empty list.</returns>
    /// <exception cref="InvalidDataException">The bytes of the block do not supply the announced number of items.</exception>
    static List<Variant> DecodeValueBlock(ValueBlockRecord record, ReadOnlyMemory<byte> stringPool)
    {
      var data = record.Payload.Span;
      var blockOffset = record.Offset;
      var position = ReadValueBlockHeader(record);
      var itemCount = record.ItemCount;

      var descriptor = record.Item;
      var values = new List<Variant>((int)itemCount);

      switch (descriptor.ItemType)
      {
        case ValueBlockItemType.Text:
          DecodeTextItems(data, ref position, itemCount, values, blockOffset);
          break;
        case ValueBlockItemType.Double:
          DecodeDoubleItems(data, ref position, itemCount, values, blockOffset);
          break;
        case ValueBlockItemType.Single:
          DecodeSingleItems(data, ref position, itemCount, descriptor.PopulatedExtent, values, blockOffset);
          break;
        case ValueBlockItemType.Int32:
        case ValueBlockItemType.UInt32:
        case ValueBlockItemType.Int16:
        case ValueBlockItemType.UInt16:
        case ValueBlockItemType.SByte:
        case ValueBlockItemType.Byte:
          DecodeIntegerItems(data, ref position, itemCount, descriptor, values, blockOffset);
          break;
        case ValueBlockItemType.TextNumeric:
          DecodeTextNumericItems(data, ref position, itemCount, stringPool, record.HasStringPool, values, blockOffset);
          break;
        case ValueBlockItemType.Complex:
          throw new InvalidOperationException("Complex value blocks must be decoded with their imaginary components.");
        default:
          return [];
      }

      if (values.Count != itemCount)
        throw new InvalidDataException($"The value block at offset {blockOffset:X} stores {itemCount} items, but only {values.Count} could be decoded.");

      // A text/numeric block always announces the full capacity of the column, not the number of filled rows, and it
      // has no marker for the populated extent: the rows behind the last filled row are simply stored as blank runs.
      // So the populated extent is the number of rows up to and including the last row that holds a value.
      if (descriptor.ItemType == ValueBlockItemType.TextNumeric)
      {
        int populatedExtent = values.Count;
        while (populatedExtent > 0 && values[populatedExtent - 1].IsEmpty)
          --populatedExtent;
        values.RemoveRange(populatedExtent, values.Count - populatedExtent);
      }

      return values;
    }

    /// <summary>Validates the common value block header and returns the offset of its first run.</summary>
    static int ReadValueBlockHeader(ValueBlockRecord record)
    {
      var data = record.Payload.Span;
      var blockOffset = record.Offset;
      if (data.Length < 2 || data[0] != 0x0A)
        throw new InvalidDataException($"The value block at offset {blockOffset:X} does not have the expected introducer.");

      var position = 1;
      var kind = data[position++];
      if (kind != 0x05 && kind != 0x04)
        throw new InvalidDataException($"The value block at offset {blockOffset:X} has an unexpected kind byte {kind:X2}.");
      if (!TryReadSpanVariableInteger(data, ref position, out var itemCount))
        throw new InvalidDataException($"The value block at offset {blockOffset:X} does not store a valid number of items.");
      if (itemCount != record.ItemCount)
        throw new InvalidDataException($"The value block at offset {blockOffset:X} announces {record.ItemCount} items in its header, but {itemCount} in its body.");
      return position;
    }

    /// <summary>Decodes the interleaved real and imaginary components of a complex value block.</summary>
    static (List<Variant> Real, List<double> Imaginary) DecodeComplexValueBlock(ValueBlockRecord record)
    {
      var data = record.Payload.Span;
      var position = ReadValueBlockHeader(record);
      var real = new List<Variant>((int)record.ItemCount);
      var imaginary = new List<double>((int)record.ItemCount);

      for (var rows = 0u; rows < record.ItemCount;)
      {
        var count = ReadSpanRunControl(data, ref position, record.ItemCount, rows, record.Offset, out _);
        RequireInsideBlock(data, position, record.Offset);
        if (data[position] == 0x0C)
        {
          if (count > int.MaxValue / 2)
            throw new InvalidDataException($"The complex literal run at offset {position:X} of the value block at offset {record.Offset:X} has an invalid length.");
          // One prediction stream covers both components, in real/imaginary order.
          var components = DecodeDoubleRun(data, ref position, 2 * count, record.Offset, false);
          for (int i = 0; i < components.Count; i += 2)
          {
            real.Add(components[i]);
            imaginary.Add(components[i + 1].IsEmpty ? double.NaN : components[i + 1].AsDouble());
          }
        }
        else if (data[position] == 0x65)
        {
          ++position;
          RequireInsideBlock(data, position, record.Offset);
          if (data[position++] != 0x64)
            throw new InvalidDataException($"The blank complex run of the value block at offset {record.Offset:X} lacks its imaginary marker.");
          for (uint i = 0; i < count; ++i)
          {
            real.Add(new Variant(double.NaN));
            imaginary.Add(double.NaN);
          }
        }
        else
        {
          var realValue = DecodeDoubleRun(data, ref position, 1, record.Offset, false)[0];
          var imaginaryValue = DecodeDoubleRun(data, ref position, 1, record.Offset, false)[0];
          for (uint i = 0; i < count; ++i)
          {
            real.Add(realValue);
            imaginary.Add(imaginaryValue.IsEmpty ? double.NaN : imaginaryValue.AsDouble());
          }
        }
        rows += count;
      }

      if (position != data.Length)
        throw new InvalidDataException($"The complex value block at offset {record.Offset:X} has {data.Length - position} unexpected trailing bytes.");
      return (real, imaginary);
    }

    /// <summary>Decodes the items of a text column: one length prefixed UTF-8 string per row.</summary>
    static void DecodeTextItems(ReadOnlySpan<byte> data, ref int position, uint itemCount, List<Variant> values, int blockOffset)
    {
      // A strict encoding is used so that a byte run that is not text makes the parser throw rather than produce
      // replacement characters.
      var utf8 = new UTF8Encoding(false, true);

      for (uint row = 0; row < itemCount; ++row)
      {
        RequireInsideBlock(data, position, blockOffset);
        var length = data[position];
        ++position;
        if (length >= 0x80)
          throw new InvalidDataException($"The text item {row} of the value block at offset {blockOffset:X} has an invalid length {length:X2}.");
        if (data.Length - position < length)
          throw new InvalidDataException($"The text item {row} of the value block at offset {blockOffset:X} reaches behind the end of the block.");

        try
        {
          values.Add(new Variant(utf8.GetString(data.Slice(position, length))));
        }
        catch (DecoderFallbackException)
        {
          throw new InvalidDataException($"The text item {row} of the value block at offset {blockOffset:X} is not valid UTF-8.");
        }

        position += length;
      }
    }

    /// <summary>Decodes the items of a double precision column.</summary>
    /// <remarks>
    /// A repeated value is either stored in a compact form - a tag that announces how many of the eight bytes of the
    /// double are present, in increments of nine - or as <c>0x64</c> for zero or <c>0x65</c> for an empty cell.
    /// <para>
    /// In a literal run, introduced by <c>0x0C</c>, every value is stored as the xor of a prediction and a small
    /// difference. Two values share one pair byte, the low nibble first. The three low bits of the nibble give the
    /// number of difference bytes - one more when the fourth bit is set - and the fourth bit selects the prediction:
    /// the last value seen for the current hash (the fcm table), or the previous value plus the last difference seen
    /// for the current delta hash (the dfcm table). Both tables are 4096 entries wide and are reset for every run.
    /// </para>
    /// </remarks>
    static void DecodeDoubleItems(ReadOnlySpan<byte> data, ref int position, uint itemCount, List<Variant> values, int blockOffset)
    {
      DecodeDoubleRows(data, ref position, itemCount, values, blockOffset, false);
    }

    /// <summary>Decodes exactly the given number of double values, reading the run controls of the rows.</summary>
    /// <param name="data">The bytes of the value block.</param>
    /// <param name="position">On input the offset of the first run control, on output the offset behind the last row.</param>
    /// <param name="rowCount">The number of rows to decode.</param>
    /// <param name="values">The decoded values are appended here.</param>
    /// <param name="blockOffset">The offset of the introducing 0x0A byte, used for the diagnostics only.</param>
    /// <param name="blanksAreEmpty">Whether the marker for "this cell and the rest of the column are empty" yields an
    /// empty value instead of a value that is not a number.</param>
    static void DecodeDoubleRows(ReadOnlySpan<byte> data, ref int position, uint rowCount, List<Variant> values, int blockOffset, bool blanksAreEmpty)
    {
      for (var rows = 0u; rows < rowCount;)
      {
        var count = ReadSpanRunControl(data, ref position, rowCount, rows, blockOffset, out _);
        values.AddRange(DecodeDoubleRun(data, ref position, count, blockOffset, blanksAreEmpty));
        rows += count;
      }
    }

    /// <summary>Decodes one run of double values and returns the values of the run.</summary>
    /// <param name="data">The bytes of the value block.</param>
    /// <param name="position">On input the offset of the first byte of the run, on output the offset behind it.</param>
    /// <param name="count">The number of values the run holds.</param>
    /// <param name="blockOffset">The offset of the introducing 0x0A byte, used for the diagnostics only.</param>
    /// <param name="blanksAreEmpty">Whether the marker for "this cell and the rest of the column are empty" yields an
    /// empty value instead of a value that is not a number.</param>
    /// <returns>The decoded values of the run.</returns>
    static List<Variant> DecodeDoubleRun(ReadOnlySpan<byte> data, ref int position, uint count, int blockOffset, bool blanksAreEmpty)
    {
      var values = new List<Variant>((int)count);

      RequireInsideBlock(data, position, blockOffset);
      var marker = data[position];

      if (marker != 0x0C)
      {
        ++position;
        double repeated;
        if (marker == 0x65)
        {
          // The rest of the column holds no values at all.
          repeated = double.NaN;
        }
        else if (marker == 0x64)
        {
          repeated = 0;
        }
        else
        {
          var storedBytes = (marker - 8) / 9;
          if (marker < 8 || storedBytes < 1 || storedBytes > 8 || (marker - 8) % 9 != 0)
            throw new InvalidDataException($"The repeated double value of the run at offset {position:X} of the value block at offset {blockOffset:X} has an invalid tag {marker:X2}.");
          if (data.Length - position < storedBytes)
            throw new InvalidDataException($"The repeated double value of the run at offset {position:X} of the value block at offset {blockOffset:X} reaches behind the end of the block.");

          // The stored bytes are the high order bytes of the IEEE 754 bit pattern, most significant first.
          ulong bits = 0;
          for (int i = 0; i < storedBytes; ++i)
            bits |= (ulong)data[position + i] << (8 * (8 - storedBytes + i));
          position += storedBytes;
          repeated = BitConverter.Int64BitsToDouble(unchecked((long)bits));
        }

        for (uint j = 0; j < count; ++j)
          values.Add(blanksAreEmpty && double.IsNaN(repeated) ? default : new Variant(repeated));

        return values;
      }

      ++position;

      ulong previous = 0;
      var fcm = new ulong[4096];
      var dfcm = new ulong[4096];
      int fcmHash = 0;
      int dfcmHash = 0;
      byte pairByte = 0;

      for (uint j = 0; j < count; ++j)
      {
        if ((j & 1) == 0)
        {
          RequireInsideBlock(data, position, blockOffset);
          pairByte = data[position];
          ++position;
        }

        var code = (j & 1) == 0 ? pairByte & 0x0F : pairByte >> 4;
        var size = code & 0x07;
        if (size >= 4)
          ++size;
        if (data.Length - position < size)
          throw new InvalidDataException($"The difference bytes of the literal run at offset {position:X} of the value block at offset {blockOffset:X} reach behind the end of the block.");

        ulong difference = 0;
        for (int k = 0; k < size; ++k)
          difference |= (ulong)data[position + k] << (8 * k);
        position += size;

        var predicted = (code & 8) == 0 ? fcm[fcmHash] : unchecked(previous + dfcm[dfcmHash]);
        var bits = predicted ^ difference;
        fcm[fcmHash] = bits;
        fcmHash = (int)(((uint)fcmHash << 6 ^ bits >> 48) & 0xfff);

        var delta = unchecked(bits - previous);
        dfcm[dfcmHash] = delta;
        dfcmHash = (int)(((uint)dfcmHash << 2 ^ delta >> 40) & 0xfff);

        previous = bits;

        var value = BitConverter.Int64BitsToDouble(unchecked((long)bits));
        // Origin marks a blank cell with a magic double instead of leaving the bits at zero.
        values.Add(value == BlankDouble ? default : new Variant(value));
      }

      // The second nibble of a pair byte is unused when the run holds an odd number of values.
      if ((count & 1) != 0 && (pairByte & 0xF0) != 0)
        throw new InvalidDataException($"The literal run of the value block at offset {blockOffset:X} ends with a pair byte that announces a value behind the end of the run.");

      return values;
    }

    /// <summary>Decodes the items of a text numeric column, which mix numbers, blanks and strings.</summary>
    /// <param name="data">The bytes of the value block.</param>
    /// <param name="position">On input the offset of the first item, on output the offset behind the block.</param>
    /// <param name="itemCount">The number of items stored in the value block.</param>
    /// <param name="stringPool">The string pool that stands behind the value block, or empty when the block has none.</param>
    /// <param name="hasStringPool">Whether the column has a string pool, as the framing of the block established it.</param>
    /// <param name="values">The decoded values.</param>
    /// <param name="blockOffset">The offset of the introducing 0x0A byte, used for the diagnostics only.</param>
    /// <remarks>
    /// <para>
    /// A run of rows is introduced by <c>ff ff</c>, its row count and its kind: 0 for numbers, 1 for string references.
    /// Both kinds use literal and repeated run controls. A standalone number starts with <c>00 00</c> followed by a
    /// compact double or <c>65</c> for a blank; <c>01 00</c> introduces a single string reference. References are
    /// variable-length integers; zero is a blank, and other references are one-based byte offsets into the decompressed
    /// string region of the pool. The block is closed by <c>ce fa</c>.
    /// </para>
    /// <para>
    /// A column without a string pool cannot reference a string, so its string items are written into the block: a
    /// length byte below 0x80 and the UTF-8 bytes, the length 0 being the blank. These are the columns whose strings
    /// are cell references, announced by the <c>_Storage_Cell_Ref_Data_</c> property set behind the value block.
    /// </para>
    /// <para>
    /// The encoded capacity of the block covers the whole column, so the blank rows at its end are decoded as empty
    /// cells.
    /// </para>
    /// </remarks>
    static void DecodeTextNumericItems(ReadOnlySpan<byte> data, ref int position, uint itemCount, ReadOnlyMemory<byte> stringPool, bool hasStringPool, List<Variant> values, int blockOffset)
    {
      // A row that holds a string stores only a reference into the string pool behind the value block. The rows are
      // remembered and resolved once the pool is read. A column without such a pool writes the string into the
      // block itself, exactly like a text column does.
      var references = new List<(int Row, uint Reference)>();

      for (var rows = 0u; rows < itemCount;)
      {
        if (data.Length - position < 3)
          throw new InvalidDataException($"The text numeric items of the value block at offset {blockOffset:X} are truncated at offset {position:X}.");

        if (data[position] == 0xFF && data[position + 1] == 0xFF)
        {
          position += 2;
          if (!TryReadSpanVariableInteger(data, ref position, out var count) || count == 0 || rows + count > itemCount)
            throw new InvalidDataException($"The row run of the text numeric value block at offset {blockOffset:X} announces an invalid number of rows.");

          RequireInsideBlock(data, position, blockOffset);
          var kind = data[position];
          ++position;

          if (kind == 0)
          {
            // The rows of the run carry their own run controls, exactly like a numeric value block does.
            DecodeDoubleRows(data, ref position, count, values, blockOffset, true);
          }
          else if (kind == 1)
          {
            RequireInsideBlock(data, position, blockOffset);

            for (var referenceRows = 0u; referenceRows < count;)
            {
              var referenceCount = ReadSpanRunControl(data, ref position, count, referenceRows, blockOffset, out var isLiteralRun);
              uint reference = 0;
              var inlineString = default(Variant);
              for (uint j = 0; j < referenceCount; ++j)
              {
                if (isLiteralRun || j == 0)
                {
                  if (hasStringPool)
                  {
                    if (!TryReadSpanVariableInteger(data, ref position, out reference))
                      throw new InvalidDataException($"The string references of the value block at offset {blockOffset:X} contain an invalid variable-length integer.");
                  }
                  else
                  {
                    inlineString = ReadSpanInlineString(data, ref position, blockOffset);
                  }
                }

                if (hasStringPool)
                {
                  if (reference != 0)
                    references.Add((values.Count, reference));
                  values.Add(default);
                }
                else
                {
                  values.Add(inlineString);
                }
              }
              referenceRows += referenceCount;
            }
          }
          else
          {
            throw new InvalidDataException($"The row run of the text numeric value block at offset {blockOffset:X} has the unknown kind byte {kind:X2}.");
          }

          rows += count;
        }
        else if (data[position] == 0x00 && data[position + 1] == 0x00)
        {
          position += 2;
          if (data[position] == 0x65)
          {
            ++position;
            values.Add(default);
          }
          else
            values.Add(new Variant(ReadSpanCompactDouble(data, ref position, blockOffset)));
          ++rows;
        }
        else if (data[position] == 0x01 && data[position + 1] == 0x00)
        {
          position += 2;
          if (hasStringPool)
          {
            if (!TryReadSpanVariableInteger(data, ref position, out var reference))
              throw new InvalidDataException($"The string reference of the value block at offset {blockOffset:X} is not a valid variable-length integer.");
            if (reference != 0)
              references.Add((values.Count, reference));
            values.Add(default);
          }
          else
          {
            values.Add(ReadSpanInlineString(data, ref position, blockOffset));
          }
          ++rows;
        }
        else
        {
          throw new InvalidDataException($"The text numeric value block at offset {blockOffset:X} continues with the unexpected bytes {data[position]:X2} {data[position + 1]:X2} at offset {position:X}.");
        }
      }

      if (!(data.Length - position == 2 && data[position] == 0xCE && data[position + 1] == 0xFA))
        throw new InvalidDataException($"The text numeric items of the value block at offset {blockOffset:X} are not closed by CE FA at offset {position:X}.");
      position += 2;

      if (references.Count > 0 || !stringPool.IsEmpty)
      {
        var strings = ReadStringPool(stringPool, blockOffset);
        foreach (var (row, reference) in references)
        {
          if (reference > int.MaxValue || !strings.TryGetValue((int)reference, out var text))
            throw new InvalidDataException($"The text numeric value block at offset {blockOffset:X} references the invalid string offset {reference}.");

          values[row] = new Variant(text);
        }
      }
    }

    /// <summary>Reads a string that a text/numeric column without a string pool stores in the value block itself.</summary>
    /// <param name="data">The bytes of the value block.</param>
    /// <param name="position">On input the offset of the length byte, on output the offset behind the string.</param>
    /// <param name="blockOffset">The offset of the introducing 0x0A byte, used for the diagnostics only.</param>
    /// <returns>The string, or an empty variant for the length 0, which is the blank of the cell.</returns>
    static Variant ReadSpanInlineString(ReadOnlySpan<byte> data, ref int position, int blockOffset)
    {
      RequireInsideBlock(data, position, blockOffset);
      var length = data[position];
      ++position;
      if (length >= 0x80)
        throw new InvalidDataException($"The text item of the value block at offset {blockOffset:X} has an invalid length {length:X2}.");
      if (data.Length - position < length)
        throw new InvalidDataException($"The text item of the value block at offset {blockOffset:X} reaches behind the end of the block.");

      if (length == 0)
        return default;

      // A strict encoding is used so that a byte run that is not text makes the parser throw rather than produce
      // replacement characters.
      try
      {
        return new Variant(new UTF8Encoding(false, true).GetString(data.Slice(position, length)));
      }
      catch (DecoderFallbackException)
      {
        throw new InvalidDataException($"The text item of the value block at offset {blockOffset:X} is not valid UTF-8.");
      }
      finally
      {
        position += length;
      }
    }

    /// <summary>Reads a double value that is stored with a reduced number of high order bytes.</summary>
    static double ReadSpanCompactDouble(ReadOnlySpan<byte> data, ref int position, int blockOffset)
    {
      RequireInsideBlock(data, position, blockOffset);
      var marker = data[position];
      if (marker == 0x64)
      {
        ++position;
        return 0;
      }

      // The compact tag announces the number of stored high order bytes in increments of nine.
      var storedBytes = (marker - 8) / 9;
      if (marker < 8 || storedBytes < 1 || storedBytes > 8 || (marker - 8) % 9 != 0)
        throw new InvalidDataException($"The double value of the value block at offset {blockOffset:X} has the invalid compact tag {marker:X2}.");

      if (data.Length - position - 1 < storedBytes)
        throw new InvalidDataException($"The double value with the compact tag {marker:X2} of the value block at offset {blockOffset:X} reaches behind the end of the block.");

      ++position;

      // The stored bytes are the high order bytes of the IEEE 754 bit pattern, most significant first.
      ulong bits = 0;
      for (int i = 0; i < storedBytes; ++i)
        bits |= (ulong)data[position + i] << (8 * (8 - storedBytes + i));
      position += storedBytes;

      return BitConverter.Int64BitsToDouble(unchecked((long)bits));
    }

    /// <summary>Reads the body of the LZ4-compressed string pool behind a text numeric value block.</summary>
    /// <param name="pool">The string-pool body, without its variable-length prefix or closing 0A byte.</param>
    /// <param name="blockOffset">The offset of the value block, used for diagnostics.</param>
    /// <returns>The strings addressed by their one-based byte offsets in the decompressed string region.</returns>
    static Dictionary<int, string> ReadStringPool(ReadOnlyMemory<byte> pool, int blockOffset)
    {
      if (pool.Length < 33)
        throw new InvalidDataException($"The string pool of the value block at offset {blockOffset:X} is too short.");

      var body = pool.Span;

      if (body[0] != 0x01 || body[1] != 0x23 ||
          !body.Slice(2, StringPoolName.Length).SequenceEqual(StringPoolName) || body[20] != 0x05 || body[21] != 0x01)
        throw new InvalidDataException($"The string pool of the value block at offset {blockOffset:X} does not name itself _MSER_STRINGS_PSET.");

      // The property length is a varint followed by a zero byte, not a fixed-width word.
      var propertyPosition = 22;
      if (!TryReadSpanVariableInteger(body, ref propertyPosition, out var propertyLength) ||
          propertyPosition >= body.Length || body[propertyPosition++] != 0 ||
          body.Length - propertyPosition < 5 || propertyLength != body.Length - propertyPosition - 1 || body[^1] != 0)
        throw new InvalidDataException($"The string pool of the value block at offset {blockOffset:X} has an invalid property length or terminator.");

      var decodedLength = BinaryPrimitives.ReadUInt32LittleEndian(body[propertyPosition..]);
      var decoded = DecodeLz4(body[(propertyPosition + 4)..^1], decodedLength, $"string pool of the value block at offset {blockOffset:X}");
      if (decoded.Length < 28 || !decoded.AsSpan(0, 12).SequenceEqual(new byte[] { 0x77, 0x11, 0x11, 0x11, 2, 0, 1, 0, 4, 0, 0, 0 }))
        throw new InvalidDataException($"The decompressed string pool of the value block at offset {blockOffset:X} has an invalid header.");

      var stringLength = BinaryPrimitives.ReadUInt32LittleEndian(decoded.AsSpan(16));
      var stringCount = BinaryPrimitives.ReadUInt32LittleEndian(decoded.AsSpan(20));
      if (stringLength != decoded.Length - 28 || stringCount > stringLength ||
          !decoded.AsSpan(decoded.Length - 4).SequenceEqual(new byte[4]))
        throw new InvalidDataException($"The decompressed string pool of the value block at offset {blockOffset:X} has an invalid string length, count or terminator.");

      // The pool count is independent of the number of row references, which may repeat or be zero (blank).
      var region = decoded.AsSpan(24, (int)stringLength);
      var strings = new Dictionary<int, string>();
      var utf8 = new UTF8Encoding(false, true);
      for (int position = 0; position < region.Length;)
      {
        var length = region[position..].IndexOf((byte)0);
        if (length <= 0)
          throw new InvalidDataException($"The string pool of the value block at offset {blockOffset:X} contains an empty or unterminated string.");
        try
        {
          strings.Add(position + 1, utf8.GetString(region.Slice(position, length)));
        }
        catch (DecoderFallbackException ex)
        {
          throw new InvalidDataException($"The string pool of the value block at offset {blockOffset:X} contains invalid UTF-8.", ex);
        }
        position += length + 1;
      }

      if (strings.Count != stringCount)
        throw new InvalidDataException($"The string pool of the value block at offset {blockOffset:X} announces {stringCount} strings, but stores {strings.Count}.");

      return strings;
    }

    /// <summary>Decodes a raw LZ4 block, checking its announced output size.</summary>
    static byte[] DecodeLz4(ReadOnlySpan<byte> data, uint decodedLength, string context)
    {
      // Every extension byte adds at most 255 output bytes, so this also bounds allocations from corrupt headers.
      if (decodedLength > int.MaxValue || decodedLength > 255L * data.Length)
        throw new InvalidDataException($"The {context} announces an invalid decompressed length {decodedLength}.");

      var decoded = new byte[(int)decodedLength];
      int position = 0;
      int output = 0;
      while (position < data.Length)
      {
        var token = data[position++];
        var literalLength = ReadLz4Length(data, ref position, token >> 4, context);
        if (literalLength > data.Length - position || literalLength > decoded.Length - output)
          throw new InvalidDataException($"The LZ4 literals of the {context} exceed the block length.");
        data.Slice(position, literalLength).CopyTo(decoded.AsSpan(output));
        position += literalLength;
        output += literalLength;
        if (position == data.Length)
          break;

        if (data.Length - position < 2)
          throw new InvalidDataException($"The LZ4 match of the {context} has no offset.");
        var distance = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
        position += 2;
        var matchLength = ReadLz4Length(data, ref position, token & 0x0F, context);
        if (distance == 0 || distance > output || matchLength > decoded.Length - output - 4)
          throw new InvalidDataException($"The LZ4 match of the {context} has an invalid offset or length.");
        matchLength += 4;

        // LZ4 matches may overlap their source, so a bulk copy would not reproduce repeated patterns.
        for (int i = 0; i < matchLength; ++i)
        {
          decoded[output] = decoded[output - distance];
          ++output;
        }
      }

      if (output != decoded.Length)
        throw new InvalidDataException($"The {context} decompresses to {output} bytes instead of {decoded.Length}.");
      return decoded;
    }

    /// <summary>Reads a literal or match length, including the LZ4 extension bytes.</summary>
    static int ReadLz4Length(ReadOnlySpan<byte> data, ref int position, int length, string context)
    {
      if (length == 15)
      {
        byte extension;
        do
        {
          if (position >= data.Length)
            throw new InvalidDataException($"An LZ4 length of the {context} is truncated.");
          extension = data[position++];
          if (length > int.MaxValue - extension)
            throw new InvalidDataException($"An LZ4 length of the {context} is too large.");
          length += extension;
        } while (extension == 255);
      }
      return length;
    }

    /// <summary>Decodes the items of a single precision column: every value is the four raw little endian bytes.</summary>
    /// <remarks>
    /// The block covers every row the sheet provides, so the rows behind the populated extent are stored as zero. They
    /// are empty cells rather than the number zero.
    /// </remarks>
    static void DecodeSingleItems(ReadOnlySpan<byte> data, ref int position, uint itemCount, int populatedExtent, List<Variant> values, int blockOffset)
    {
      for (var rows = 0u; rows < itemCount;)
      {
        var count = ReadSpanRunControl(data, ref position, itemCount, rows, blockOffset, out var isLiteralRun);
        var storedValues = isLiteralRun ? count : 1u;

        if (data.Length - position < 4 * (int)storedValues)
          throw new InvalidDataException($"The single values of the run at offset {position:X} of the value block at offset {blockOffset:X} reach behind the end of the block.");

        for (uint j = 0; j < count; ++j)
        {
          var element = isLiteralRun ? j : 0u;
          var bits = unchecked((int)BitConverter.ToUInt32(data.Slice(position + 4 * (int)element, 4)));
          if (populatedExtent >= 0 && values.Count >= populatedExtent)
          {
            if (bits != 0)
              throw new InvalidDataException($"The row {values.Count} of the value block at offset {blockOffset:X} stands behind the populated extent {populatedExtent} but does not store zero.");
            values.Add(new Variant(double.NaN));
          }
          else
            values.Add(new Variant(BitConverter.Int32BitsToSingle(bits)));
        }

        position += 4 * (int)storedValues;

        rows += count;
      }
    }

    /// <summary>Decodes the items of an integer column.</summary>
    /// <remarks>
    /// The width of the element selects the encoding: an 8 bit value is one raw byte, a 16 bit value is its two little
    /// endian bytes, and a 32 bit value is a 7 bit per byte little endian variable length integer. Signed 32 bit values
    /// use zigzag encoding; all-ones values are preserved as valid numeric values in the observed fixtures. Zero padding
    /// after a known populated extent represents empty cells, while zero within that extent remains numeric.
    /// </remarks>
    static void DecodeIntegerItems(ReadOnlySpan<byte> data, ref int position, uint itemCount, ValueBlockItemDescriptor descriptor, List<Variant> values, int blockOffset)
    {
      for (var rows = 0u; rows < itemCount;)
      {
        var count = ReadSpanRunControl(data, ref position, itemCount, rows, blockOffset, out var isLiteralRun);
        var storedValues = isLiteralRun ? count : 1u;
        var decoded = new double[storedValues];

        for (uint i = 0; i < storedValues; ++i)
        {
          switch (descriptor.ElementWidth)
          {
            case 1:
              RequireInsideBlock(data, position, blockOffset);
              decoded[i] = descriptor.ItemType == ValueBlockItemType.Byte ? data[position] : (sbyte)data[position];
              ++position;
              break;
            case 2:
              if (data.Length - position < 2)
                throw new InvalidDataException($"The {descriptor.ItemType} value at offset {position:X} of the value block at offset {blockOffset:X} reaches behind the end of the block.");
              var shortValue = (short)(data[position] | (data[position + 1] << 8));
              position += 2;
              decoded[i] = descriptor.ItemType == ValueBlockItemType.UInt16 ? (ushort)shortValue : shortValue;
              break;
            case 4:
              if (!TryReadSpanVariableInteger(data, ref position, out var unsignedValue))
                throw new InvalidDataException($"The {descriptor.ItemType} value at offset {position:X} of the value block at offset {blockOffset:X} is not a valid variable length integer.");
              if (descriptor.ItemType == ValueBlockItemType.UInt32)
                decoded[i] = unsignedValue;
              else
                decoded[i] = unchecked((int)(unsignedValue >> 1) ^ -((int)unsignedValue & 1));
              break;
            default:
              throw new InvalidDataException($"The value block at offset {blockOffset:X} stores {descriptor.ItemType} values of the unsupported element width {descriptor.ElementWidth:X2}.");
          }
        }

        for (uint j = 0; j < count; ++j)
        {
          var value = decoded[isLiteralRun ? j : 0];
          if (descriptor.PopulatedExtent >= 0 && values.Count >= descriptor.PopulatedExtent)
          {
            if (value != 0)
              throw new InvalidDataException($"The row {values.Count} of the value block at offset {blockOffset:X} stands behind the populated extent {descriptor.PopulatedExtent} but does not store zero.");
            values.Add(new Variant(double.NaN));
          }
          else
            values.Add(new Variant(value));
        }

        rows += count;
      }
    }

    /// <summary>Reads the control value of a run and reports how many values the run holds.</summary>
    /// <param name="data">The bytes of the value block.</param>
    /// <param name="position">On input the offset of the control value, on output the offset directly behind it.</param>
    /// <param name="itemCount">The number of items stored in the value block.</param>
    /// <param name="rowsConsumed">The number of items decoded so far.</param>
    /// <param name="blockOffset">The offset of the introducing 0x0A byte, used for the diagnostics only.</param>
    /// <param name="isLiteralRun">Whether the run holds different values instead of one repeated value.</param>
    /// <returns>The number of values of the run.</returns>
    static uint ReadSpanRunControl(ReadOnlySpan<byte> data, ref int position, uint itemCount, uint rowsConsumed, int blockOffset, out bool isLiteralRun)
    {
      RequireInsideBlock(data, position, blockOffset);
      if (!TryReadSpanVariableInteger(data, ref position, out var control))
        throw new InvalidDataException($"The value block at offset {blockOffset:X} does not store a valid run control value.");

      isLiteralRun = (control & 1) != 0;

      // An even control value announces control/2 equal values, an odd one announces control/2 + 1 different values.
      var count = control / 2 + (isLiteralRun ? 1u : 0u);
      if (count == 0 || rowsConsumed + count > itemCount)
        throw new InvalidDataException($"The run control value {control} of the value block at offset {blockOffset:X} announces {count} values, although only {itemCount - rowsConsumed} value(s) of {itemCount} are missing.");

      return count;
    }

    /// <summary>Throws when the position is behind the end of the value block.</summary>
    static void RequireInsideBlock(ReadOnlySpan<byte> data, int position, int blockOffset)
    {
      if (position >= data.Length)
        throw new InvalidDataException($"The value block at offset {blockOffset:X} ends before the byte at its offset {position:X}.");
    }
  }
}
