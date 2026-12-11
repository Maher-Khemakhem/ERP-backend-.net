using SupermarketErp.Api.Shared;

namespace SupermarketErp.Api.Tests;

/// <summary>The paging contract shared by every list endpoint (the Java backend has the same cases in PagingTest).</summary>
public sealed class PagingTests
{
    private static readonly int[] Sixty = Enumerable.Range(1, 60).ToArray();

    [Fact]
    public void No_page_or_size_means_the_whole_list()
    {
        Assert.Null(PageParams.Of(null, null));
        Assert.Same(Sixty, Paging.Respond(Sixty, null));
    }

    [Fact]
    public void Defaults_are_page_one_of_twenty_five()
    {
        Assert.Equal(new PageParams(1, 10), PageParams.Of(null, 10));
        Assert.Equal(new PageParams(3, PageParams.DefaultSize), PageParams.Of(3, null));
    }

    [Fact]
    public void Out_of_range_values_are_refused()
    {
        Assert.Equal("page must be 1 or more", Assert.Throws<DomainValidationException>(() => PageParams.Of(0, 10)).Message);
        Assert.Equal("size must be between 1 and 100", Assert.Throws<DomainValidationException>(() => PageParams.Of(1, 0)).Message);
        Assert.Equal("size must be between 1 and 100", Assert.Throws<DomainValidationException>(() => PageParams.Of(1, 101)).Message);
    }

    [Fact]
    public void Slice_returns_the_page_and_its_totals()
    {
        var page = Paging.Slice(Sixty, new PageParams(2, 25),
            new Dictionary<string, long> { ["all"] = 60 }, new Dictionary<string, string> { ["t"] = "1.000" });

        Assert.Equal(Sixty[25..50], page.Items);
        Assert.Equal(2, page.Page);
        Assert.Equal(60, page.TotalItems);
        Assert.Equal(3, page.TotalPages);
        Assert.Equal(60, page.Counts["all"]);
        Assert.Equal("1.000", page.Totals["t"]);
    }

    [Fact]
    public void A_page_past_the_end_returns_the_last_page()
    {
        var page = Paging.Slice(Sixty, new PageParams(9, 25));

        Assert.Equal(3, page.Page);
        Assert.Equal(Sixty[50..], page.Items);
    }

    [Fact]
    public void An_empty_list_is_page_one_of_one()
    {
        var page = Paging.Slice(Array.Empty<int>(), new PageParams(4, 25));

        Assert.Equal(1, page.Page);
        Assert.Equal(1, page.TotalPages);
        Assert.Empty(page.Items);
    }

    [Fact]
    public void Search_is_trimmed_case_insensitive_and_bounded()
    {
        var needle = TextSearch.Needle("  LAIT ");

        Assert.Equal("lait", needle);
        Assert.True(TextSearch.Matches(needle, null, "Lait demi-écrémé"));
        Assert.False(TextSearch.Matches(needle, "Pain"));
        Assert.True(TextSearch.Matches(string.Empty, "anything"));
        Assert.Equal("q cannot exceed 120 characters",
            Assert.Throws<DomainValidationException>(() => TextSearch.Needle(new string('x', 121))).Message);
    }

    [Fact]
    public void Filters_accept_allowed_values_in_any_case()
    {
        var allowed = new HashSet<string> { "OPEN", "PAID" };

        Assert.Null(TextSearch.Filter("status", null, allowed));
        Assert.Null(TextSearch.Filter("status", " all ", allowed));
        Assert.Equal("OPEN", TextSearch.Filter("status", "open", allowed));
        Assert.Equal("Unknown status: late",
            Assert.Throws<DomainValidationException>(() => TextSearch.Filter("status", "late", allowed)).Message);
    }
}
