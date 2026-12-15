#region Copyright

/////////////////////////////////////////////////////////////////////////////
//    Altaxo:  a data processing and data plotting program
//    Copyright (C) 2002-2024 Dr. Dirk Lellinger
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
using System.IO;
using System.Linq;
using System.Text;
using Altaxo.Data;
using static Altaxo.Serialization.Origin.Opju.OriginOpjuImportOptions;

namespace Altaxo.Serialization.Origin.Opju
{
  /// <summary>
  /// Importer for Origin project files.
  /// </summary>
  public record OriginOpjuImporter : IFileImporter
  {
    /// <inheritdoc />
    public (IReadOnlyList<string> FileExtensions, string Explanation) GetFileExtensions()
    {
      return ([".opju"], "Origin project files (*.opju)");
    }

    /// <inheritdoc/>
    public object CheckOrCreateImportOptions(object? importOptions)
    {
      return (importOptions as OriginOpjuImportOptions) ?? new OriginOpjuImportOptions();
    }

    /// <inheritdoc />
    public IAltaxoTableDataSource? CreateTableDataSource(IReadOnlyList<string> fileNames, object importOptions)
    {
      return new OriginOpjuImportDataSource(fileNames, (OriginOpjuImportOptions)importOptions);
    }


    /// <inheritdoc />
    public double GetProbabilityForBeingThisFileFormat(string fileName)
    {
      double p = 0;
      var fe = GetFileExtensions();
      if (fe.FileExtensions.ToHashSet().Contains(Path.GetExtension(fileName).ToLowerInvariant()))
      {
        p += 0.5;
      }

      try
      {
        using (var stream = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
          var version = OriginOpjuParser.CheckFile(stream);
          if (version.IsOpju == true)
          {
            p += 0.5;
          }
        }
      }
      catch
      {
        p = 0;
      }

      return p;
    }


    /// <summary>
    /// Imports the specified file into the project.
    /// </summary>
    /// <param name="fileName">Name of the file.</param>
    /// <param name="importOptions">The options for import.</param>
    /// <returns>An error message, or null if successful.</returns>
    public string? Import(string fileName, object importOptions)
    {
      var importOptionsX = (OriginOpjuImportOptions)importOptions;
      var stb = new StringBuilder();

      var parser = new OriginOpjuParser();

      parser.ParseIntoRecords(new FileInfo(fileName));


      if (importOptionsX.ImportBooks)
      {
        CreateTablesFromBooks(parser, importOptionsX, stb);
      }

      if (importOptionsX.ImportMatrices)
      {
        CreateTablesFromMatrices(parser, importOptionsX, stb);
      }

      if (importOptionsX.ImportGraphs)
      {
        CreateGraphsFromGraphs(parser, importOptionsX, stb);
      }

      if (importOptionsX.ImportNotes)
      {
        CreateTextDocumentsFromNotes(parser, importOptionsX, stb);
      }

      return null;
    }

    private void CreateGraphsFromGraphs(OriginOpjuParser parser, OriginOpjuImportOptions importOptions, StringBuilder stb)
    {
      foreach (var srcGraph in parser.Graphs)
      {
        CreateGraphFromGraph(srcGraph, importOptions, stb);
      }
    }



    private void CreateTablesFromBooks(OriginOpjuParser parser, OriginOpjuImportOptions importOptionsX, StringBuilder stb)
    {
      foreach (var srcBook in parser.Books)
      {
        CreateTablesFromBook(srcBook, importOptionsX, stb);
      }
    }

    private void CreateTablesFromBook(OriginOpjuParser.Book srcBook, OriginOpjuImportOptions importOptions, StringBuilder stb)
    {
      var srcPath = srcBook.FolderName;
      var srcName = srcBook.Name;
      if (!importOptions.ForceUsingShortBookName && !string.IsNullOrWhiteSpace(srcBook.LongName))
      {
        srcName = srcBook.LongName;
      }

      bool hasMultipleSheets = srcBook.Sheets.Count > 1;

      int sheetIndex = -1;
      foreach (var sheet in srcBook.Sheets)
      {
        ++sheetIndex;
        var destPath = Altaxo.Main.ProjectFolder.Combine(importOptions.AltaxoBaseFolderName, srcPath);

        switch (importOptions.NamingSchemeForTables)
        {
          case OriginOpjuImportOptions.TableNamingScheme.UseBookNameAsFolderAndSheetNameAsTableName:
            destPath = Altaxo.Main.ProjectFolder.Combine(destPath, srcName);
            destPath = Altaxo.Main.ProjectFolder.Combine(destPath, sheet.Name);
            break;
          case OriginOpjuImportOptions.TableNamingScheme.UseBookNameHyphenSheetNameAsTableName:
            destPath = Altaxo.Main.ProjectFolder.Combine(destPath, $"{srcName}-{sheet.Name}");
            break;
          case OriginOpjuImportOptions.TableNamingScheme.UseBookNameAsTableName:
            if (hasMultipleSheets)
            {
              srcName = $"{srcName}{sheetIndex}";
            }
            destPath = Altaxo.Main.ProjectFolder.Combine(destPath, srcName);
            break;
          case OriginOpjuImportOptions.TableNamingScheme.UseBookNameOrBookNameHyphenSheetNameAsTableName:
            if (hasMultipleSheets)
            {
              srcName = $"{srcName}{importOptions.NameSpacer}{sheet.Name}";
            }
            destPath = Altaxo.Main.ProjectFolder.Combine(destPath, srcName);
            break;
          default:
            throw new System.NotImplementedException($"Naming scheme {importOptions.NamingSchemeForTables} is not implemented.");
        }

        if (!Current.Project.DataTableCollection.TryGetValue(destPath, out var destTable))
        {
          destTable = new DataTable();
          destTable.Name = destPath;
          Current.Project.DataTableCollection.Add(destTable);
        }
        else
        {
          if (importOptions.OverwriteBehavior == OverwriteMode.SkipSilently)
            return;
          else if (importOptions.OverwriteBehavior == OverwriteMode.SkipWithWarning)
          {
            stb.AppendLine($"Warning: Table '{destPath}' already exists. Skipping import.");
            return;
          }

        }

        // now import the data from the sheet into the table

        destTable.DataColumns.RemoveColumnsAll();
        destTable.PropCols.RemoveColumnsAll();
        destTable.Notes.Clear();
        destTable.Notes.Write(srcBook.Comment);
        ImportFromOriginSheet(sheet, destTable, importOptions);
      }
    }

    void ImportFromOriginSheet(OriginOpjuParser.Sheet srcSheet, Altaxo.Data.DataTable destTable, OriginOpjuImportOptions importOptions)
    {
      int? groupNumber = null;
      foreach (var srcColumn in srcSheet.Columns)
      {
        if (srcColumn.ColumnType == SpreadColumnType.X)
        {
          groupNumber = groupNumber.HasValue ? groupNumber.Value + 1 : 0;
        }
        var (name, dataColumn, columnKind) = OriginColumnToAltaxoColumn(srcColumn);


        string destColumnName = srcColumn.Name;
        if (!string.IsNullOrWhiteSpace(srcColumn.LongName))
        {
          if (importOptions.ForceUsingShortColumnName)
          {
            destTable.PropCols.EnsureExistence("LongName", typeof(TextColumn), ColumnKind.V, 0)[destTable.DataColumns.GetColumnNumber(dataColumn)] = srcColumn.LongName;
          }
          else
          {
            destColumnName = srcColumn.LongName;
          }

          destColumnName = srcColumn.LongName;
        }

        destTable.DataColumns.Add(dataColumn, destColumnName, columnKind, groupNumber ?? 0);

        if (!string.IsNullOrWhiteSpace(srcColumn.Unit))
        {
          destTable.PropCols.EnsureExistence("Unit", typeof(TextColumn), ColumnKind.V, 0)[destTable.DataColumns.GetColumnNumber(dataColumn)] = srcColumn.Unit;
        }
        if (!string.IsNullOrWhiteSpace(srcColumn.Comment))
        {
          destTable.PropCols.EnsureExistence("Comment", typeof(TextColumn), ColumnKind.V, 0)[destTable.DataColumns.GetColumnNumber(dataColumn)] = srcColumn.Comment;
        }
        if (!string.IsNullOrWhiteSpace(srcColumn.Formula))
        {
          destTable.PropCols.EnsureExistence("Formula", typeof(TextColumn), ColumnKind.V, 0)[destTable.DataColumns.GetColumnNumber(dataColumn)] = srcColumn.Formula;
        }
      }
    }

    private void CreateTablesFromMatrices(OriginOpjuParser parser, OriginOpjuImportOptions importOptions, StringBuilder stb)
    {
    }

    private void CreateTextDocumentsFromNotes(OriginOpjuParser parser, OriginOpjuImportOptions importOptions, StringBuilder stb)
    {
      foreach (var srcNote in parser.Notes)
      {
        CreateTextDocumentFromNote(importOptions, srcNote, stb);
      }
    }

    private void CreateGraphFromGraph(OriginOpjuParser.Graph srcGraph, OriginOpjuImportOptions importOptionsX, StringBuilder stb)
    {
      if (!srcGraph.IsPreviewImageAvailable)
      {
        stb.AppendLine($"Warning: Graph '{srcGraph.Name}' does not have a preview image. Skipping import.");
        return;
      }

      var srcPath = srcGraph.FolderName;
      var srcName = srcGraph.Name;
      if (!importOptionsX.ForceUsingShortGraphName && !string.IsNullOrWhiteSpace(srcGraph.LongName))
      {
        srcName = srcGraph.LongName;
      }
      var destPath = Altaxo.Main.ProjectFolder.Combine(importOptionsX.AltaxoBaseFolderName, srcPath);
      destPath = Altaxo.Main.ProjectFolder.Combine(destPath, srcName);


      if (!Current.Project.GraphDocumentCollection.TryGetValue(destPath, out var destGraph))
      {
        destGraph = new Altaxo.Graph.Gdi.GraphDocument();
        destGraph.Name = destPath;
        Current.Project.GraphDocumentCollection.Add(destGraph);
      }
      else
      {
        if (importOptionsX.OverwriteBehavior == OverwriteMode.SkipSilently)
        {
          return;
        }
        else if (importOptionsX.OverwriteBehavior == OverwriteMode.SkipWithWarning)
        {
          stb.AppendLine($"Warning: Graph document '{destPath}' already exists. Skipping import.");
          return;
        }
      }

      using var stream = srcGraph.GetPreviewImageStream();
      var imageProxy = Altaxo.Drawing.ImageProxy.FromStream(stream, srcGraph.Name);
      var image = new Altaxo.Graph.Gdi.Shapes.EmbeddedImageGraphic(new Altaxo.Geometry.PointD2D(0, 0), imageProxy);
      destGraph.RootLayer.Size = (Altaxo.Geometry.PointD2D)imageProxy.Size;
      destGraph.RootLayer.GraphObjects.Clear();
      destGraph.RootLayer.GraphObjects.Add(image);
    }

    private static void CreateTextDocumentFromNote(OriginOpjuImportOptions importOptions, OriginOpjuParser.Note srcNote, System.Text.StringBuilder stb)
    {
      var srcPath = srcNote.FolderName;
      var srcName = srcNote.Name;
      if (!importOptions.ForceUsingShortNoteName && !string.IsNullOrWhiteSpace(srcNote.LongName))
      {
        srcName = srcNote.LongName;
      }

      var destPath = Altaxo.Main.ProjectFolder.Combine(importOptions.AltaxoBaseFolderName, srcPath);
      destPath = Altaxo.Main.ProjectFolder.Combine(destPath, srcName);

      if (!Current.Project.TextDocumentCollection.TryGetValue(destPath, out var destNote))
      {
        destNote = new Altaxo.Text.TextDocument();
        destNote.Name = destPath;
        Current.Project.TextDocumentCollection.Add(destNote);
      }
      else
      {
        if (importOptions.OverwriteBehavior == OverwriteMode.SkipSilently)
        {
          return;
        }
        else if (importOptions.OverwriteBehavior == OverwriteMode.SkipWithWarning)
        {
          stb.AppendLine($"Warning: Text document '{destPath}' already exists. Skipping import.");
          return;
        }
      }

      destNote.Notes.Clear();
      destNote.Notes.Write(srcNote.Comment);
      destNote.SourceText = srcNote.Text;
    }


    /// <summary>
    /// Translates Origin's column type to the equivalent in Altaxo
    /// </summary>
    /// <param name="ctype">Origin's column type.</param>
    /// <returns>Altaxo's column type.</returns>
    public static ColumnKind OriginColumnTypeToAltaxoColumnType(SpreadColumnType ctype)
    {
      return ctype switch
      {
        SpreadColumnType.X => ColumnKind.X,
        SpreadColumnType.Y => ColumnKind.V,
        SpreadColumnType.Z => ColumnKind.Z,
        SpreadColumnType.XErr => ColumnKind.Err,
        SpreadColumnType.YErr => ColumnKind.Err,
        SpreadColumnType.Label => ColumnKind.Label,
        SpreadColumnType.Ignore => ColumnKind.V,
        SpreadColumnType.Group => ColumnKind.V,
        SpreadColumnType.Subject => ColumnKind.V,
        _ => throw new System.NotImplementedException($"SpreadColumnType {ctype} (0x{(int)ctype:X2}) is not implemented!"),
      };
    }

    /// <summary>
    /// Creates an Altaxo column using a Origin spread column.
    /// </summary>
    /// <param name="spreadColumn">Origin spread column.</param>
    /// <returns>An Altaxo column. The exact type depends on the type of Origin's spread column.</returns>
    /// <exception cref="System.NotImplementedException">Thrown when the Origin column uses a value type that is not supported for conversion.</exception>
    public static (string name, DataColumn dataColumn, ColumnKind kind) OriginColumnToAltaxoColumn(SpreadColumn spreadColumn)
    {
      DataColumn dataColumn;
      var lenData = Math.Max(0, Math.Min(spreadColumn.Data?.Count ?? 0, spreadColumn.EndRow - spreadColumn.BeginRow));
      switch (spreadColumn.ValueType)
      {
        case ValueType.Day:
        case ValueType.Month:
          dataColumn = new DoubleColumn();
          break;
        case ValueType.Date:
        case ValueType.Time:
          dataColumn = new DateTimeColumn();
          break;
        case ValueType.Numeric:
          dataColumn = new DoubleColumn();
          break;
        case ValueType.Text:
          dataColumn = new TextColumn();
          break;
        case ValueType.TextNumeric:
          {
            bool isAnyText = false;
            for (int i = 0; i < lenData; ++i)
            {
              isAnyText |= spreadColumn.Data[i].IsString && !string.IsNullOrEmpty(spreadColumn.Data[i].AsString());
            }
            dataColumn = isAnyText ? new TextColumn() : new DoubleColumn();
          }
          break;
        default:
          throw new System.NotImplementedException();
      }
      ;

      for (int i = 0, j = spreadColumn.BeginRow; i < lenData; i++, j++)
      {
        var v = spreadColumn.Data[i];
        if (dataColumn is DoubleColumn dc)
        {
          if (v.IsDouble)
          {
            dc[j] = v.AsDouble();
          }
          else
          {
            if (double.TryParse(v.AsString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vv))
              dc[j] = vv;
          }
        }
        else if (dataColumn is DateTimeColumn dtc)
        {
          if (v.IsDouble)
          {
            var d = v.AsDouble();
            if (double.IsNaN(d))
            {
              dtc[j] = DateTime.MinValue;
            }
            else
            {
              try
              {
                switch (spreadColumn.ValueType)
                {
                  case ValueType.Day:
                    dtc[j] = DateTime.MinValue + TimeSpan.FromDays(v.AsDouble());
                    break;
                  case ValueType.Month:
                    dtc[j] = new DateTime(1, (int)v.AsDouble(), 1);
                    break;
                  case ValueType.Time:
                    dtc[j] = DateTime.MinValue + TimeSpan.FromDays(v.AsDouble());
                    break;
                  default:
                    dtc[j] = Opj.OriginOpjParser.DoubleToPosixTime(v.AsDouble());
                    break;
                }
              }
              catch
              {
                dtc[j] = DateTime.MinValue;
              }
            }
          }
          else
          {
            if (DateTime.TryParse(v.AsString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var vt))
              dtc[j] = vt;
          }
        }
        else
        {
          if (v.IsDouble)
          {
            dataColumn[j] = v.AsDouble().ToString(System.Globalization.CultureInfo.InvariantCulture);
          }
          else
          {
            dataColumn[j] = v.AsString();
          }
        }
      }
      return (spreadColumn.Name, dataColumn, OriginColumnTypeToAltaxoColumnType(spreadColumn.ColumnType));
    }
  }
}
