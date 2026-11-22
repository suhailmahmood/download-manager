/// <summary>The batch window's rules: sequence expansion and padding, pasted lists, limits, and the count and site summaries.</summary>
static class BatchInputTests
{
    [Group("presentation: batch input")]
    static Task Rules(TestContext test)
    {
        test.Check("lines: trimmed, empty ones dropped, each once", BatchInput.Lines("a\n a \n\nb\r\na").SequenceEqual(new[] { "a", "b" }));

        // a pasted list
        {
            var empty = BatchInput.Pasted(" \n ", out var e0);
            test.Check("list: an empty box is no list and no complaint", empty == null && e0 == "");
            var bad = BatchInput.Pasted("https://a.com/1\nftp://b.com/2", out var e1);
            test.Check("list: a non-http line is named", bad == null && e1 == "Not a valid http(s) URL: ftp://b.com/2", e1);
            var many = BatchInput.Pasted(string.Join("\n", Enumerable.Range(0, BatchInput.MaxCount + 1).Select(i => $"https://a.com/{i}")), out var e2);
            test.Check("list: more than the limit is refused", many == null && e2 == $"At most {BatchInput.MaxCount} URLs at once.", e2);
            var ok = BatchInput.Pasted("https://a.com/1\nhttps://a.com/1\n http://b.com/2 ", out var e3);
            test.Check("list: repeated lines count once", ok != null && e3 == null && ok.SequenceEqual(new[] { "https://a.com/1", "http://b.com/2" }));
        }

        // a numbered sequence
        {
            List<string>? Seq(string pattern, string from, string to, BatchPadding pad, string len, out string? error) =>
                BatchInput.Sequence(pattern, from, to, pad, len, out error);
            test.Check("range: an empty pattern is no list and no complaint", Seq("  ", "1", "3", BatchPadding.Auto, "3", out var e0) == null && e0 == "");
            test.Check("range: the pattern needs a *", Seq("https://a.com/x.png", "1", "3", BatchPadding.Auto, "3", out var e1) == null && e1 == "The URL needs a * where the number goes.", e1);
            test.Check("range: both numbers are needed", Seq("https://a.com/*.png", "", "3", BatchPadding.Auto, "3", out var e2) == null && e2 == "Enter the first and last number.", e2);
            test.Check("range: To below From is refused", Seq("https://a.com/*.png", "5", "3", BatchPadding.Auto, "3", out var e3) == null && e3 == "\"To\" must not be smaller than \"From\".", e3);
            test.Check("range: more than the limit is refused", Seq("https://a.com/*.png", "1", (BatchInput.MaxCount + 1).ToString(), BatchPadding.Auto, "3", out var e4) == null
                && e4 == $"At most {BatchInput.MaxCount} URLs at once.", e4);
            test.Check("range: a non-http pattern is refused", Seq("ftp://a.com/*.png", "1", "3", BatchPadding.Auto, "3", out var e5) == null && e5 == "Enter a valid http(s) URL.", e5);

            var auto = Seq(" https://a.com/p-*.png ", "8", "10", BatchPadding.Auto, "5", out var e6);
            test.Check("range: Auto pads to the longest number, pattern trimmed", e6 == null && auto!.SequenceEqual(new[] { "https://a.com/p-08.png", "https://a.com/p-09.png", "https://a.com/p-10.png" }),
                auto == null ? e6 : string.Join(" ", auto));
            var none = Seq("https://a.com/*", "8", "10", BatchPadding.None, "5", out _);
            test.Check("range: None does not pad", none!.SequenceEqual(new[] { "https://a.com/8", "https://a.com/9", "https://a.com/10" }));
            var custom = Seq("https://a.com/*", "1", "2", BatchPadding.Custom, "3", out _);
            test.Check("range: Custom pads to the typed length", custom!.SequenceEqual(new[] { "https://a.com/001", "https://a.com/002" }));
            var blank = Seq("https://a.com/*", "1", "2", BatchPadding.Custom, "", out _);
            test.Check("range: Custom with no length does not pad", blank!.SequenceEqual(new[] { "https://a.com/1", "https://a.com/2" }));
        }

        // the summaries under the input
        {
            test.Check("count: nothing yet, one, many", BatchInput.Count(BatchKind.Range, null, "") == "No URLs yet"
                && BatchInput.Count(BatchKind.Range, new() { "a" }, "") == "1 URL" && BatchInput.Count(BatchKind.Range, new() { "a", "b" }, "") == "2 URLs");
            test.Check("count: a list tells the duplicates it dropped", BatchInput.Count(BatchKind.List, new() { "a", "b" }, "a\na\nb") == "2 URLs · 1 duplicate removed"
                && BatchInput.Count(BatchKind.List, new() { "a" }, "a\n a\na\n") == "1 URL · 2 duplicates removed"
                && BatchInput.Count(BatchKind.List, new() { "a", "b" }, "a\nb") == "2 URLs");
            test.Check("count: a sequence ignores the list box", BatchInput.Count(BatchKind.Range, new() { "a" }, "x\nx\nx") == "1 URL");
            var sites = BatchInput.Sites(new() { "https://youtube.com/1", "https://www.youtube.com/2", "https://example.com/a", "https://a.org/x", "https://b.org/y", "not a url" });
            test.Check("sites: most frequent first, www. dropped, at most three named", sites == "youtube.com ×2, example.com, a.org, +1 more", sites);
            test.Check("sites: a single host", BatchInput.Sites(new() { "https://a.com/1" }) == "a.com");
        }
        return Task.CompletedTask;
    }
}
