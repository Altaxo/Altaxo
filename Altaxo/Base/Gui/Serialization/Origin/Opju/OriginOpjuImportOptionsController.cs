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

using System.Collections.Generic;
using Altaxo.Gui.Common;
using Altaxo.Serialization.Origin.Opju;

namespace Altaxo.Gui.Serialization.Origin.Opju
{
  /// <summary>
  /// View interface for editing <see cref="OriginOpjuImportOptions"/>.
  /// </summary>
  public interface IOriginOpjuImportOptionsView : IDataContextAwareView { }

  /// <summary>
  /// Controller for editing <see cref="OriginOpjuImportOptions"/>.
  /// </summary>
  [ExpectedTypeOfView(typeof(IOriginOpjuImportOptionsView))]
  [UserControllerForObject(typeof(OriginOpjuImportOptions))]
  public class OriginOpjuImportOptionsController : MVCANControllerEditImmutableDocBase<OriginOpjuImportOptions, IOriginOpjuImportOptionsView>
  {
    /// <inheritdoc/>
    public override IEnumerable<ControllerAndSetNullMethod> GetSubControllers()
    {
      yield break;
    }

    #region Bindings

    /// <summary>
    /// Gets or sets the Altaxo folder name where imported items are placed.
    /// </summary>
    public string AltaxoBaseFolderName
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(AltaxoBaseFolderName));
        }
      }
    }


    /// <summary>
    /// Gets or sets whether books are imported.
    /// </summary>
    public bool ImportBooks
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ImportBooks));
        }
      }
    }


    /// <summary>
    /// Gets or sets whether matrices are imported.
    /// </summary>
    public bool ImportMatrices
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ImportMatrices));
        }
      }
    }


    /// <summary>
    /// Gets or sets whether graphs are imported.
    /// </summary>
    public bool ImportGraphs
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ImportGraphs));
        }
      }
    }




    /// <summary>
    /// Gets or sets whether notes are imported.
    /// </summary>
    public bool ImportNotes
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ImportNotes));
        }
      }
    }


    /// <summary>
    /// Gets or sets whether only the short book name is used, even when a long name is available.
    /// </summary>
    public bool ForceUsingShortBookName
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ForceUsingShortBookName));
        }
      }
    }


    /// <summary>
    /// Gets or sets whether only the short column name is used, even when a long name is available.
    /// </summary>
    public bool ForceUsingShortColumnName
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ForceUsingShortColumnName));
        }
      }
    }

    /// <summary>
    /// Gets or sets whether only the short graph name is used, even when a long name is available.
    /// </summary>
    public bool ForceUsingShortGraphName
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ForceUsingShortGraphName));
        }
      }
    }



    /// <summary>
    /// Gets or sets whether only the short note name is used, even when a long name is available.
    /// </summary>
    public bool ForceUsingShortNoteName
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(ForceUsingShortNoteName));
        }
      }
    }



    /// <summary>
    /// Gets or sets the table naming scheme used for imported books and matrices.
    /// </summary>
    public ItemsController<OriginOpjuImportOptions.TableNamingScheme> NamingSchemeForTables
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field?.Dispose();
          field = value;
          OnPropertyChanged(nameof(NamingSchemeForTables));
        }
      }
    }


    /// <summary>
    /// Gets or sets the spacer between book and sheet names when they are combined.
    /// </summary>
    public string NameSpacer
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field = value;
          OnPropertyChanged(nameof(NameSpacer));
        }
      }
    }



    /// <summary>
    /// Gets or sets how existing destination items are handled during import.
    /// </summary>
    public ItemsController<OriginOpjuImportOptions.OverwriteMode> OverwriteBehavior
    {
      get => field;
      set
      {
        if (!(field == value))
        {
          field?.Dispose();
          field = value;
          OnPropertyChanged(nameof(OverwriteBehavior));
        }
      }
    }


    #endregion

    /// <inheritdoc/>
    protected override void Initialize(bool initData)
    {
      base.Initialize(initData);

      if (initData)
      {
        AltaxoBaseFolderName = _doc.AltaxoBaseFolderName;
        ImportBooks = _doc.ImportBooks;
        ImportGraphs = _doc.ImportGraphs;
        ImportMatrices = _doc.ImportMatrices;
        ImportNotes = _doc.ImportNotes;
        ForceUsingShortBookName = _doc.ForceUsingShortBookName;
        ForceUsingShortColumnName = _doc.ForceUsingShortColumnName;
        ForceUsingShortGraphName = _doc.ForceUsingShortGraphName;
        ForceUsingShortNoteName = _doc.ForceUsingShortNoteName;
        NamingSchemeForTables = new ItemsController<OriginOpjuImportOptions.TableNamingScheme>(new Collections.SelectableListNodeList(_doc.NamingSchemeForTables));
        OverwriteBehavior = new ItemsController<OriginOpjuImportOptions.OverwriteMode>(new Collections.SelectableListNodeList(_doc.OverwriteBehavior));
        NameSpacer = _doc.NameSpacer;
      }
    }

    /// <inheritdoc/>
    public override bool Apply(bool disposeController)
    {
      _doc = _doc with
      {
        AltaxoBaseFolderName = AltaxoBaseFolderName,
        ImportBooks = ImportBooks,
        ImportMatrices = ImportMatrices,
        ImportGraphs = ImportGraphs,
        ImportNotes = ImportNotes,
        ForceUsingShortBookName = ForceUsingShortBookName,
        ForceUsingShortColumnName = ForceUsingShortColumnName,
        ForceUsingShortGraphName = ForceUsingShortGraphName,
        ForceUsingShortNoteName = ForceUsingShortNoteName,
        NamingSchemeForTables = NamingSchemeForTables.SelectedValue,
        OverwriteBehavior = OverwriteBehavior.SelectedValue,
        NameSpacer = NameSpacer
      };

      return ApplyEnd(true, disposeController);
    }

  }
}
