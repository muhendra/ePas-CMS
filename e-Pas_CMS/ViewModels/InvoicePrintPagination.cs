using System;
using System.Collections.Generic;
using System.Linq;

namespace e_Pas_CMS.ViewModels;

public static class InvoicePrintPagination
{
    public const int MaxRowsPerPage = 30;
    public const int FinalPageRows = 12;

    public static List<List<InvoicePrintLineVM>> Split(List<InvoicePrintLineVM> lines)
    {
        var pages = new List<List<InvoicePrintLineVM>>();
        var offset = 0;
        while (lines.Count - offset > FinalPageRows)
        {
            var remaining = lines.Count - offset;
            // Full continuation pages when possible; otherwise reserve actual rows
            // on the closing sheet rather than creating an empty closing table.
            var count = remaining > MaxRowsPerPage ? MaxRowsPerPage : remaining - FinalPageRows;
            pages.Add(lines.GetRange(offset, count));
            offset += count;
        }
        pages.Add(lines.Skip(offset).ToList());
        return pages;
    }
}
