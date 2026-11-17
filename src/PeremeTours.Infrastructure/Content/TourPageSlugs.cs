using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PeremeTours.Infrastructure.Persistence;

namespace PeremeTours.Infrastructure.Content;

// The readable addresses of a tour detail page are stored in the page's saved document: "slug" is the Turkish one
// (pereme.com.tr/tur/{slug}) and "slugEn" the English one (pereme.com.tr/en/tour/{slugEn}). Only tour detail pages
// ("tour-{id}") have them; a page without a Turkish slug is reached by its tour number.
//
// The documents are read and compared here, never searched in SQL: the column is jsonb in PostgreSQL, where text
// search on it fails and the stored text is re-formatted. There is one row per tour, so reading them all is cheap.
internal sealed record TourPageAddresses(string? Slug, string? SlugEn);

internal static class TourPageSlugs
{
    // Tour number -> addresses, for every tour detail page that has at least one.
    public static async Task<Dictionary<int, TourPageAddresses>> LoadAsync(PeremeToursDbContext db, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, TourPageAddresses>();
        foreach (var (key, addresses) in await ReadAllAsync(db, cancellationToken))
        {
            if (int.TryParse(key.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) result[id] = addresses;
        }
        return result;
    }

    // Key of the tour detail page that uses this address in the given language, or null.
    public static async Task<string?> FindKeyAsync(PeremeToursDbContext db, string slug, bool english, CancellationToken cancellationToken)
    {
        foreach (var (key, addresses) in await ReadAllAsync(db, cancellationToken))
        {
            if ((english ? addresses.SlugEn : addresses.Slug) == slug) return key;
        }
        return null;
    }

    private static async Task<List<(string Key, TourPageAddresses Addresses)>> ReadAllAsync(PeremeToursDbContext db, CancellationToken cancellationToken)
    {
        var rows = await db.TourPages.AsNoTracking()
            .Where(page => page.Key.StartsWith("tour-"))
            .Select(page => new { page.Key, page.ContentJson })
            .ToListAsync(cancellationToken);
        var result = new List<(string, TourPageAddresses)>();
        foreach (var row in rows)
        {
            if (Read(row.ContentJson) is { } addresses) result.Add((row.Key, addresses));
        }
        return result;
    }

    private static TourPageAddresses? Read(string contentJson)
    {
        try
        {
            using var document = JsonDocument.Parse(contentJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var slug = Text(document.RootElement, "slug");
            var slugEn = Text(document.RootElement, "slugEn");
            return slug is null && slugEn is null ? null : new(slug, slugEn);
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
