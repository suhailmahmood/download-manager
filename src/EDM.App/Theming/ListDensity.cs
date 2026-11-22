using System.Windows;

namespace EDM.App.Theming;

/// <summary>Row sizes for the download list (<see cref="UiSettings.ListDensity"/>: 0 regular, 1 compact, 2 dense), written as app-wide resources.</summary>
public static class ListDensity
{
    public static void Apply()
    {
        var r = Application.Current.Resources;
        switch (UiSettings.Current.ListDensity)
        {
            case 1:
                r["RowPad"] = new Thickness(12, 6, 12, 6); r["RowGap"] = new Thickness(20, 0, 20, 3);
                r["RowIcon"] = 30.0; r["RowIconFont"] = 15.0; r["RowBarMargin"] = new Thickness(0, 4, 0, 3);
                r["RowNameSize"] = 14.0; r["RowDetailSize"] = 12.0;
                break;
            case 2:
                r["RowPad"] = new Thickness(10, 3, 10, 3); r["RowGap"] = new Thickness(20, 0, 20, 2);
                r["RowIcon"] = 22.0; r["RowIconFont"] = 11.0; r["RowBarMargin"] = new Thickness(0, 2, 0, 1);
                r["RowNameSize"] = 13.0; r["RowDetailSize"] = 11.0;
                break;
            default:
                r["RowPad"] = new Thickness(14, 12, 14, 12); r["RowGap"] = new Thickness(20, 0, 20, 6);
                r["RowIcon"] = 42.0; r["RowIconFont"] = 20.0; r["RowBarMargin"] = new Thickness(0, 8, 0, 7);
                r["RowNameSize"] = 14.0; r["RowDetailSize"] = 12.0;
                break;
        }
    }
}
