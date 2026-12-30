using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>Finds channels whose name contains every word of a search, in any order.</summary>
internal static class ChannelNameSearch
{
    public const int MinLength = 2;

    public static IQueryable<ProviderChannel> WhereNameMatches(this IQueryable<ProviderChannel> channels, string search)
    {
        foreach (var word in search.ToUpperInvariant().Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = "%" + word.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
            channels = channels.Where(x => EF.Functions.Like(x.DisplayName.ToUpper(), pattern, @"\"));
        }

        return channels;
    }
}
