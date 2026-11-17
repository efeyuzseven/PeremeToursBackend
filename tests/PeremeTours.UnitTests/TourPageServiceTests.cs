using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PeremeTours.Application.Content;
using PeremeTours.Application.Tours;
using PeremeTours.Infrastructure.Content;
using PeremeTours.Infrastructure.Persistence;
using PeremeTours.Infrastructure.Tours;

namespace PeremeTours.UnitTests;

public sealed class TourPageServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly PeremeToursDbContext _db;
    private readonly FakeTours _tours = new();
    private readonly FakeImages _images = new();
    private readonly TourPageService _service;

    public TourPageServiceTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<PeremeToursDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _service = new(_db, _tours, _images, _images);
    }

    [Fact]
    public async Task EveryServiceAndProviderTourHasAnEditablePageWithoutCreatingTours()
    {
        var result = await _service.ListAdminAsync(CancellationToken.None);
        Assert.Equal(6, result.Count);
        Assert.Equal(4, result.Count(page => page.ExternalTourId is null));
        Assert.Contains(result, page => page.Key == "tour-41");
        Assert.Contains(result, page => page.Key == "tour-42");
        Assert.All(result, page => { Assert.NotEmpty(page.Document.Tr.Title); Assert.NotEmpty(page.Document.En.Title); });
        Assert.Empty(await _db.TourPages.ToListAsync());
        Assert.Empty(await _db.TourTickets.ToListAsync());
    }

    [Fact]
    public async Task LayoutBothLanguagesAndSectionOrderPersistIndependentlyOfTourCardContent()
    {
        var original = (await _service.GetAsync("sunset", false, CancellationToken.None))!;
        var document = original.Document with { HeroLayout = "split", Tr = original.Document.Tr with { Title = "Özel Türkçe başlık" },
            En = original.Document.En with { Title = "Custom English title" },
            Sections = original.Document.Sections.Reverse().Select(section => section with { IsVisible = false }).ToArray() };
        await _service.UpdateAsync("sunset", document, CancellationToken.None);
        _db.ChangeTracker.Clear();
        var saved = (await _service.GetAsync("sunset", false, CancellationToken.None))!;
        Assert.Equal("split", saved.Document.HeroLayout);
        Assert.Equal("Özel Türkçe başlık", saved.Document.Tr.Title);
        Assert.Equal("Custom English title", saved.Document.En.Title);
        Assert.Equal("highlights", saved.Document.Sections[0].Id);
        Assert.All(saved.Document.Sections, section => Assert.False(section.IsVisible));
        Assert.True(saved.IsCustomized);
        Assert.NotNull(saved.UpdatedAtUtc);
        Assert.Empty(await _db.TourContents.ToListAsync());
        Assert.Empty(await _db.TourTickets.ToListAsync());
    }

    [Fact]
    public async Task HiddenProviderTourCannotBeExposedThroughItsDetailPage()
    {
        var editable = (await _service.GetAsync("tour-42", true, CancellationToken.None))!;
        Assert.Equal(42, editable.ExternalTourId);
        await _service.UpdateAsync("tour-42", editable.Document, CancellationToken.None);
        Assert.Null(await _service.GetAsync("tour-42", false, CancellationToken.None));
        Assert.NotNull(await _service.GetAsync("tour-41", false, CancellationToken.None));
    }

    [Fact]
    public async Task TourDetailPagesAreReachedByTheirOwnAddressWhichStaysUnique()
    {
        var page = (await _service.GetAsync("tour-41", true, CancellationToken.None))!;
        Assert.Null(page.Document.Slug);
        await _service.UpdateAsync("tour-41", page.Document with { Slug = "gun-batimi-turu" }, CancellationToken.None);
        var found = await _service.GetBySlugAsync("gun-batimi-turu", false, CancellationToken.None);
        Assert.Equal("tour-41", found!.Key);
        Assert.Equal("gun-batimi-turu", found.Document.Slug);
        Assert.Null(await _service.GetBySlugAsync("gun-batimi", false, CancellationToken.None));
        Assert.Null(await _service.GetBySlugAsync("Gun-Batimi-Turu", false, CancellationToken.None));
        Assert.Null(await _service.GetBySlugAsync("x\"y", false, CancellationToken.None));

        // Another tour cannot take the address; the page that has it can be saved again with it.
        var other = (await _service.GetAsync("tour-42", true, CancellationToken.None))!;
        await Assert.ThrowsAsync<TourPageSlugConflictException>(() =>
            _service.UpdateAsync("tour-42", other.Document with { Slug = "gun-batimi-turu" }, CancellationToken.None));
        await _service.UpdateAsync("tour-41", page.Document with { Slug = "gun-batimi-turu", HeroLayout = "split" }, CancellationToken.None);

        // A hidden tour stays unreachable by its address, and service pages never get one.
        await _service.UpdateAsync("tour-42", other.Document with { Slug = "gizli-tur" }, CancellationToken.None);
        Assert.Null(await _service.GetBySlugAsync("gizli-tur", false, CancellationToken.None));
        var service = (await _service.GetAsync("sunset", true, CancellationToken.None))!;
        Assert.Null((await _service.UpdateAsync("sunset", service.Document with { Slug = "ozel-adres" }, CancellationToken.None))!.Document.Slug);
        Assert.Null(await _service.GetBySlugAsync("ozel-adres", false, CancellationToken.None));

        // Clearing the address goes back to the tour number.
        Assert.Null((await _service.UpdateAsync("tour-41", page.Document with { Slug = " " }, CancellationToken.None))!.Document.Slug);
        Assert.Null(await _service.GetBySlugAsync("gun-batimi-turu", false, CancellationToken.None));
    }

    [Fact]
    public async Task TurkishAndEnglishAddressesAreSeparateAndEachUniqueWithinItsLanguage()
    {
        var page = (await _service.GetAsync("tour-41", true, CancellationToken.None))!;
        await _service.UpdateAsync("tour-41", page.Document with { Slug = "gun-batimi-turu", SlugEn = "sunset-cruise" }, CancellationToken.None);
        Assert.Equal("tour-41", (await _service.GetBySlugAsync("sunset-cruise", true, CancellationToken.None))!.Key);
        Assert.Equal("tour-41", (await _service.GetBySlugAsync("gun-batimi-turu", false, CancellationToken.None))!.Key);
        // An address is only found in its own language.
        Assert.Null(await _service.GetBySlugAsync("sunset-cruise", false, CancellationToken.None));
        Assert.Null(await _service.GetBySlugAsync("gun-batimi-turu", true, CancellationToken.None));

        // Another tour may reuse a word across languages, but not within the same language.
        var other = (await _service.GetAsync("tour-42", true, CancellationToken.None))!;
        await _service.UpdateAsync("tour-42", other.Document with { Slug = "sunset-cruise", SlugEn = "gun-batimi-turu" }, CancellationToken.None);
        await Assert.ThrowsAsync<TourPageSlugConflictException>(() =>
            _service.UpdateAsync("tour-42", other.Document with { SlugEn = "sunset-cruise" }, CancellationToken.None));

        // Service pages never get an English address, and clearing it removes the address.
        var service = (await _service.GetAsync("sunset", true, CancellationToken.None))!;
        Assert.Null((await _service.UpdateAsync("sunset", service.Document with { SlugEn = "special" }, CancellationToken.None))!.Document.SlugEn);
        var cleared = await _service.UpdateAsync("tour-41", page.Document with { Slug = "gun-batimi-turu", SlugEn = "" }, CancellationToken.None);
        Assert.Null(cleared!.Document.SlugEn);
        Assert.Null(await _service.GetBySlugAsync("sunset-cruise", true, CancellationToken.None));
        Assert.Equal("tour-41", (await _service.GetBySlugAsync("gun-batimi-turu", false, CancellationToken.None))!.Key);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("tour-0")]
    [InlineData("tour-041")]
    [InlineData("tour-999")]
    [InlineData("tour-2147483648")]
    [InlineData("../sunset")]
    public async Task UnknownPageKeysDoNotCreateOrExposePages(string key)
    {
        Assert.Null(await _service.GetAsync(key, false, CancellationToken.None));
        Assert.Null(await _service.UpdateAsync(key, TourPageDefaults.Create("sunset"), CancellationToken.None));
        Assert.Empty(await _db.TourPages.ToListAsync());
    }

    [Fact]
    public async Task UploadHasPageScopedIdentityAndDoesNotPublishAnUnsavedDraftImage()
    {
        await using var content = new MemoryStream([0xff, 0xd8, 0xff]);
        var uploaded = (await _service.UploadImageAsync("sunset", content, "image/jpeg", CancellationToken.None))!;
        Assert.StartsWith("/api/v1/tour-pages/sunset/images/", uploaded.Url, StringComparison.Ordinal);
        Assert.Equal("sunset", _images.LastPageKey);
        var imageId = Guid.Parse(uploaded.Url.Split('/')[^1]);
        Assert.NotNull(await _service.GetImageAsync("sunset", imageId, CancellationToken.None));
        Assert.Null(await _service.GetImageAsync("daytime", imageId, CancellationToken.None));
        var page = (await _service.GetAsync("sunset", false, CancellationToken.None))!;
        Assert.Null(page.Document.HeroImageUrl);
        await _service.UpdateAsync("sunset", page.Document with { HeroImageUrl = uploaded.Url }, CancellationToken.None);
        Assert.Equal(uploaded.Url, (await _service.GetAsync("sunset", false, CancellationToken.None))!.Document.HeroImageUrl);
        // Pages saved before hero slides existed have none; saved slides come back in order.
        Assert.Null(page.Document.HeroSlideUrls);
        await _service.UpdateAsync("sunset", page.Document with { HeroSlideUrls = [uploaded.Url, "/assets/second.webp"] }, CancellationToken.None);
        Assert.Equal([uploaded.Url, "/assets/second.webp"], (await _service.GetAsync("sunset", false, CancellationToken.None))!.Document.HeroSlideUrls);
    }

    [Fact]
    public async Task CategoryDefaultsRemainAvailableWhenProviderIsUnavailable()
    {
        _tours.Unavailable = true;
        var page = await _service.GetAsync("daytime", false, CancellationToken.None);
        Assert.NotNull(page);
        Assert.Equal("daytime", page.CategoryKey);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private sealed class FakeImages : ITourImageStorage, ITourPageImageStorage
    {
        public string? LastPageKey { get; private set; }
        public Task<string> SavePageImageAsync(string pageKey, Stream content, string contentType, CancellationToken cancellationToken)
        { LastPageKey = pageKey; return Task.FromResult($"tour-images/pages/{pageKey}/mock.jpg"); }
        public Task<TourImageFile?> GetAsync(string objectKey, string? contentType, CancellationToken cancellationToken)
            => Task.FromResult<TourImageFile?>(new([0xff, 0xd8, 0xff], "image/jpeg"));
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string> SaveAsync(int externalTourId, Stream content, string contentType, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeTours : ITourContentService
    {
        public bool Unavailable { get; set; }
        public Task<IReadOnlyList<AdminTourContentItem>> ListAdminAsync(CancellationToken cancellationToken)
            => Unavailable ? throw new TourCatalogUnavailableException("test") : Task.FromResult<IReadOnlyList<AdminTourContentItem>>([
                new(41, 1, "sunset", "Sunset", "Sunset source", "Sunset TR", "Sunset EN", null, null, null, null, null, false, 0, true, false, null),
                new(42, 2, "daytime", "Daytime", "Hidden tour", null, null, null, null, null, null, null, false, 1, false, false, null),
            ]);
        public Task<IReadOnlyList<PublicTourItem>> ListPublicAsync(CancellationToken cancellationToken)
            => Unavailable ? throw new TourCatalogUnavailableException("test") : Task.FromResult<IReadOnlyList<PublicTourItem>>([
                new(41, 1, "sunset", "Sunset", "Sunset source", "Sunset TR", "Sunset EN", null, null, null, null, null, 0),
            ]);
        public Task<AdminTourContentItem?> UpdateAsync(int externalTourId, UpdateTourContentCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdminTourContentItem?> UploadImageAsync(int externalTourId, Stream content, string contentType, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteImageAsync(int externalTourId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<TourImageFile?> GetImageAsync(int externalTourId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
