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

using System.Collections.Generic;

namespace Altaxo.Serialization.Origin.Opju
{
  /// <summary>
  /// Import options for importing Origin .opj project files.
  /// </summary>
  public record OriginOpjuImportOptions : Main.IImmutable
  {
    /// <summary>
    /// Folder name in Altaxo where to import the data to.
    /// </summary>
    public string AltaxoBaseFolderName { get; init; } = "";

    /// <summary>
    /// If true, books are imported.
    /// </summary>
    public bool ImportBooks { get; init; } = true;

    /// <summary>
    /// If true, matrices are imported.
    /// </summary>
    public bool ImportMatrices { get; init; } = true;

    /// <summary>
    /// Gets or initializes a value indicating whether graphs are imported.
    /// </summary>
    public bool ImportGraphs { get; init; } = true;

    /// <summary>
    /// If true, Notes are imported.
    /// </summary>
    public bool ImportNotes { get; init; } = true;

    /// <summary>
    /// If true, only the short name of the book is used. If false, the long name is used if it is set.
    /// </summary>
    public bool ForceUsingShortBookName { get; init; }

    /// <summary>
    /// If true, only the short name of the graph is used. If false, the long name is used if it is set.
    /// </summary>
    public bool ForceUsingShortGraphName { get; init; }

    /// <summary>
    /// If true, only the short name of the column is used. If false, the long name is used if it is set.
    /// </summary>
    public bool ForceUsingShortColumnName { get; init; }

    /// <summary>
    /// If true, only the short name of the Note is used. If false, the long name is used if it is set.
    /// </summary>
    public bool ForceUsingShortNoteName { get; init; }

    /// <summary>
    /// Designates how an Altaxo table name is derived from a Book/sheet name combination (or a matrix/sheet name combination).
    /// </summary>
    public enum TableNamingScheme
    {
      /// <summary>
      /// Uses the book name as a folder and puts the table using the sheet name in that folder).
      /// </summary>
      UseBookNameAsFolderAndSheetNameAsTableName,

      /// <summary>
      /// Uses BookName-SheetName as the table name.
      /// </summary>
      UseBookNameHyphenSheetNameAsTableName,

      /// <summary>
      /// Uses only the book name as the table name. If another sheet exists in the book, the name is then appended with a 0, 1, 2, etc.
      /// </summary>
      UseBookNameAsTableName,

      /// <summary>
      /// If the book has only one sheet, the book name is used as the table name. If the book has more than one sheet, BookName-SheetName is used as the table name.
      /// </summary>
      UseBookNameOrBookNameHyphenSheetNameAsTableName,
    }

    /// <summary>
    /// Naming scheme for Altaxo's data tables.
    /// </summary>
    public TableNamingScheme NamingSchemeForTables { get; init; } = TableNamingScheme.UseBookNameOrBookNameHyphenSheetNameAsTableName;

    /// <summary>
    /// Spacer between book name and sheet name.
    /// </summary>
    public string NameSpacer { get; init; } = "-";

    /// <summary>
    /// Designates the behavior if a destination project item already exists.
    /// </summary>
    public enum OverwriteMode
    {
      /// <summary>
      /// If a table or note already exists, it is overwritten.
      /// </summary>
      Overwrite,

      /// <summary>
      /// If a table already exists, it is skipped silently, without issuing a warning.
      /// </summary>
      SkipSilently,

      /// <summary>
      /// If a table or note already exists, it is skipped, but a warning is issued.
      /// </summary>
      SkipWithWarning,
    }
    /// <summary>
    /// Designates the behavior if a project item already exist in the destination.
    /// </summary>
    public OverwriteMode OverwriteBehavior { get; init; } = OverwriteMode.Overwrite;

    /// <summary>
    /// Gets the full paths to the imported data parts in the Origin file, for example a spreadsheet, a spreadsheet in Excel, or a matrix.
    /// </summary>
    /// <remarks>
    /// If the collection is empty, all data parts are imported.
    /// </remarks>
    public IReadOnlyList<string> PathsOfImportedData { get; init; } = [];

    #region Serialization

    /// <summary>
    /// XML serialization surrogate for <see cref="OriginOpjuImportOptions"/>.
    /// </summary>
    [Altaxo.Serialization.Xml.XmlSerializationSurrogateFor(typeof(OriginOpjuImportOptions), 0)]
    public class SerializationSurrogate0 : Altaxo.Serialization.Xml.IXmlSerializationSurrogate
    {
      /// <inheritdoc/>
      public void Serialize(object o, Altaxo.Serialization.Xml.IXmlSerializationInfo info)
      {
        var s = (OriginOpjuImportOptions)o;

        info.AddValue("AltaxoBaseFolderName", s.AltaxoBaseFolderName);
        info.AddValue("ImportBooks", s.ImportBooks);
        info.AddValue("ImportMatrices", s.ImportMatrices);
        info.AddValue("ImportGraphs", s.ImportGraphs);
        info.AddValue("ImportNotes", s.ImportNotes);
        info.AddValue("ForceUsingShortBookName", s.ForceUsingShortBookName);
        info.AddValue("ForceUsingShortGraphName", s.ForceUsingShortGraphName);
        info.AddValue("ForceUsingShortNoteName", s.ForceUsingShortNoteName);
        info.AddValue("ForceUsingShortColumnName", s.ForceUsingShortColumnName);
        info.AddEnum("NamingSchemeForTables", s.NamingSchemeForTables);
        info.AddValue("NameSpacer", s.NameSpacer);
        info.AddEnum("OverwriteBehavior", s.OverwriteBehavior);
        info.AddArray("PathsOfImportedData", s.PathsOfImportedData, s.PathsOfImportedData.Count);
      }

      /// <inheritdoc/>
      public object Deserialize(object? o, Altaxo.Serialization.Xml.IXmlDeserializationInfo info, object? parent)
      {
        var altaxoBaseFolderName = info.GetString("AltaxoBaseFolderName");
        var importBooks = info.GetBoolean("ImportBooks");
        var importMatrices = info.GetBoolean("ImportMatrices");
        var importGraphs = info.GetBoolean("ImportGraphs");
        var importNotes = info.GetBoolean("ImportNotes");
        var forceUsingShortBookName = info.GetBoolean("ForceUsingShortBookName");
        var forceUsingShortGraphName = info.GetBoolean("ForceUsingShortGraphName");
        var forceUsingShortNoteName = info.GetBoolean("ForceUsingShortNoteName");
        var forceUsingShortColumnName = info.GetBoolean("ForceUsingShortColumnName");
        var nameSpacer = info.GetString("NameSpacer");
        var namingSchemeForTables = info.GetEnum<TableNamingScheme>("NamingSchemeForTables");
        var overwriteBehavior = info.GetEnum<OverwriteMode>("OverwriteBehavior");
        var pathsOfImportedGraphs = info.GetArrayOfStrings("PathsOfImportedGraphs");

        return o is null ? new OriginOpjuImportOptions
        {
          AltaxoBaseFolderName = altaxoBaseFolderName,
          ImportBooks = importBooks,
          ImportMatrices = importMatrices,
          ImportGraphs = importGraphs,
          ImportNotes = importNotes,
          ForceUsingShortBookName = forceUsingShortBookName,
          ForceUsingShortGraphName = forceUsingShortGraphName,
          ForceUsingShortNoteName = forceUsingShortNoteName,
          ForceUsingShortColumnName = forceUsingShortColumnName,
          NameSpacer = nameSpacer,
          NamingSchemeForTables = namingSchemeForTables,
          OverwriteBehavior = overwriteBehavior,
        } :
          ((OriginOpjuImportOptions)o) with
          {
            AltaxoBaseFolderName = altaxoBaseFolderName,
            ImportBooks = importBooks,
            ImportMatrices = importMatrices,
            ImportGraphs = importGraphs,
            ImportNotes = importNotes,
            ForceUsingShortBookName = forceUsingShortBookName,
            ForceUsingShortGraphName = forceUsingShortGraphName,
            ForceUsingShortNoteName = forceUsingShortNoteName,
            ForceUsingShortColumnName = forceUsingShortColumnName,
            NameSpacer = nameSpacer,
            NamingSchemeForTables = namingSchemeForTables,
            OverwriteBehavior = overwriteBehavior,
          };
      }
    }
    #endregion
  }

}
