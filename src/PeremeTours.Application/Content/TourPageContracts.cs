using System.ComponentModel.DataAnnotations;
using PeremeTours.Application.Tours;

namespace PeremeTours.Application.Content;

public sealed record TourPageDocument(
    [Required, RegularExpression("^(cover|split)$")] string HeroLayout,
    [StringLength(2000)] string? HeroImageUrl,
    [Required] TourPageLanguageContent Tr,
    [Required] TourPageLanguageContent En,
    [Required, MaxLength(8)] IReadOnlyList<TourPageSection> Sections,
    // Extra hero images shown after HeroImageUrl; with at least one, the site turns the hero into a slider.
    [MaxLength(8)] IReadOnlyList<string>? HeroSlideUrls = null,
    // Tour detail pages only: the readable Turkish address (pereme.com.tr/tur/{slug}). Null or empty keeps the tour number.
    [StringLength(120), RegularExpression("^[a-z0-9]+(-[a-z0-9]+)*$")] string? Slug = null,
    // Tour detail pages only: the English address (pereme.com.tr/en/tour/{slugEn}). Null or empty means the page has
    // no English address of its own and both languages are shown at the Turkish one.
    [StringLength(120), RegularExpression("^[a-z0-9]+(-[a-z0-9]+)*$")] string? SlugEn = null
);

public sealed record TourPageLanguageContent(
    [Required, StringLength(100)] string Eyebrow,
    [Required, StringLength(200)] string Title,
    [Required, StringLength(3000)] string Intro,
    [Required, StringLength(80)] string BookingLabel,
    [Required, StringLength(200)] string ToursHeading,
    [Required, StringLength(320)] string SeoDescription,
    // Null means "never edited" so the site shows its default booking card notes; an empty list hides them.
    [MaxLength(4)] IReadOnlyList<TourPageBookingNote>? BookingNotes = null,
    // Page content: either text with "## heading", "- item", "+ included", "x excluded" lines, or admin-written HTML
    // (starts with "<"). The site sanitizes HTML before rendering it.
    [StringLength(50000)] string? Details = null
);

public sealed record TourPageBookingNote(
    [Required, StringLength(80)] string Title,
    [StringLength(300)] string? Text
);

public sealed record TourPageSection(
    [Required, StringLength(80), RegularExpression("^[a-zA-Z0-9_-]+$")] string Id,
    [Required, RegularExpression("^(text|highlights|included|gallery|map)$")] string Type,
    [Required, RegularExpression("^(white|blue)$")] string Background,
    bool IsVisible,
    [Required, MaxLength(6)] IReadOnlyList<string> ImageUrls,
    [Required] TourPageSectionLanguageContent Tr,
    [Required] TourPageSectionLanguageContent En,
    // Map sections only (id "meeting-point", "route" or "service-point"): a Google Maps embed URL (https://www.google.com/maps/embed?...).
    [StringLength(2000)] string? MapUrl = null,
    // Map sections only: pins drawn by the site itself, in order (a route connects them in this order).
    [MaxLength(20)] IReadOnlyList<TourPageMapPoint>? MapPoints = null
);

public sealed record TourPageMapPoint(
    [Range(-90, 90)] double Latitude,
    [Range(-180, 180)] double Longitude,
    [Required, StringLength(120)] string NameTr,
    [StringLength(120)] string? NameEn,
    [StringLength(200)] string? NoteTr,
    [StringLength(200)] string? NoteEn
);

public sealed record TourPageSectionLanguageContent(
    [Required, StringLength(200)] string Title,
    [StringLength(6000)] string? Body,
    [Required, MaxLength(12)] IReadOnlyList<string> Items,
    [MaxLength(12)] IReadOnlyList<string>? ExcludedItems = null
);

public sealed record TourPageItem(string Key, string CategoryKey, int? ExternalTourId,
    string SourceName, TourPageDocument Document, bool IsCustomized, DateTimeOffset? UpdatedAtUtc);

public sealed record TourPageImageResult(string Url);

public sealed class TourPageImageLimitException : Exception;

// Another tour detail page already uses the requested slug.
public sealed class TourPageSlugConflictException : Exception;

public interface ITourPageService
{
    Task<IReadOnlyList<TourPageItem>> ListAdminAsync(CancellationToken cancellationToken);
    Task<TourPageItem?> GetAsync(string key, bool includeHidden, CancellationToken cancellationToken);
    // The published tour detail page reached by its readable address in that language, or null.
    Task<TourPageItem?> GetBySlugAsync(string slug, bool english, CancellationToken cancellationToken);
    Task<TourPageItem?> UpdateAsync(string key, TourPageDocument document, CancellationToken cancellationToken);
    Task<TourPageImageResult?> UploadImageAsync(string key, Stream content, string contentType, CancellationToken cancellationToken);
    Task<TourImageFile?> GetImageAsync(string key, Guid imageId, CancellationToken cancellationToken);
}
