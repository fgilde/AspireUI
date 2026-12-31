using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;

// What may be deleted is the whole point of this feature, so the decision is made over docker's own
// output and tested without a docker: a stopped app that loses its image and its data has not been
// stopped, it has been deleted.
public class StorageServiceTests
{
    // One hosted app (project aspireui-abc12345) that is currently stopped, one unrelated running
    // container, and the leftovers of neither.
    private const string Df = """
        {
          "Images": [
            {"ID":"sha256:aaa","Repository":"ghcr.io/acme/app","Tag":"1.4","Size":"350MB","UniqueSize":"119.7MB","Containers":"1","CreatedSince":"2 days ago"},
            {"ID":"sha256:bbb","Repository":"postgres","Tag":"16","Size":"420MB","UniqueSize":"420MB","Containers":"0","CreatedSince":"3 weeks ago"},
            {"ID":"sha256:ccc","Repository":"<none>","Tag":"<none>","Size":"1.2GB","UniqueSize":"1.2GB","Containers":"0","CreatedSince":"5 days ago"}
          ],
          "Containers": [
            {"ID":"c1","Names":"aspireui-abc12345-app-1","Image":"ghcr.io/acme/app:1.4","State":"exited","Size":"12MB","Labels":"com.docker.compose.project=aspireui-abc12345","CreatedAt":"2026-09-01"},
            {"ID":"c2","Names":"something-else","Image":"nginx","State":"running","Size":"4MB","Labels":"","CreatedAt":"2026-09-02"},
            {"ID":"c3","Names":"old-test","Image":"busybox","State":"exited","Size":"800kB","Labels":"","CreatedAt":"2026-08-01"},
            {"ID":"c4","Names":"aspireui","Image":"ghcr.io/fgilde/aspireui","State":"exited","Size":"90MB","Labels":"","CreatedAt":"2026-08-01"}
          ],
          "Volumes": [
            {"Name":"aspireui-abc12345_data","Links":"0","Size":"2.5GB","Driver":"local","Labels":"com.docker.compose.project=aspireui-abc12345"},
            {"Name":"aspireui-data","Links":"0","Size":"40MB","Driver":"local","Labels":""},
            {"Name":"some-project_photos","Links":"1","Size":"600GB","Driver":"local","Labels":""},
            {"Name":"planned-but-never-started","Links":"0","Size":"0B","Driver":"local","Labels":""},
            {"Name":"7afb8d052d1e","Links":"0","Size":"120MB","Driver":"local","Labels":"com.docker.volume.anonymous="}
          ],
          "BuildCache": [
            {"ID":"b1","Size":"10GB","InUse":"false"},
            {"ID":"b2","Size":"2GB","InUse":"true"}
          ]
        }
        """;

    private static StorageReport Report() =>
        StorageService.Classify(Df, ["aspireui-abc12345"], ["planned-but-never-started"], c => c.Name == "aspireui");

    private static StorageGroup Group(string kind) => Report().Groups.Single(g => g.Kind == kind);
    private static IEnumerable<string> Names(string kind) => Group(kind).Items.Select(i => i.Name);

    [Fact]
    public void A_stopped_hosted_app_keeps_its_container_its_image_and_its_data()
    {
        var report = Report();
        Assert.DoesNotContain("aspireui-abc12345-app-1", Names(StorageService.Containers));
        Assert.DoesNotContain("aspireui-abc12345_data", Names(StorageService.Volumes));
        Assert.DoesNotContain("ghcr.io/acme/app:1.4", Names(StorageService.Images));

        var kept = report.InUse.Single(i => i.Name == "aspireui-abc12345_data");
        Assert.Contains("aspireui-abc12345", kept.Reason);
    }

    [Fact]
    public void AspireUI_never_offers_itself_or_its_own_data()
    {
        Assert.DoesNotContain("aspireui", Names(StorageService.Containers));
        Assert.DoesNotContain("aspireui-data", Names(StorageService.Volumes));
    }

    [Fact]
    public void A_running_container_and_the_volume_attached_to_it_stay()
    {
        Assert.DoesNotContain("something-else", Names(StorageService.Containers));
        Assert.DoesNotContain("some-project_photos", Names(StorageService.Volumes));
    }

    [Fact]
    public void A_volume_a_saved_stack_asks_for_is_not_an_abandoned_one()
    {
        // Nothing is attached to it and it carries no label — it looks exactly like a leftover, and
        // the only thing that tells them apart is the stack that is waiting to use it.
        Assert.DoesNotContain("planned-but-never-started", Names(StorageService.Volumes));
    }

    [Fact]
    public void What_is_left_over_is_offered_with_a_reason()
    {
        Assert.Equal(["postgres:16", "<untagged>"], Names(StorageService.Images).Order().Reverse());
        Assert.Equal(["old-test"], Names(StorageService.Containers));
        Assert.Equal(["7afb8d052d1e"], Names(StorageService.Volumes));

        Assert.All(Report().Groups.SelectMany(g => g.Items), i => Assert.NotEmpty(i.Reason));
        Assert.Contains("anonymous", Group(StorageService.Volumes).Items.Single().Reason);
    }

    [Fact]
    public void The_sizes_add_up_to_what_would_actually_come_back()
    {
        // Images count what is theirs alone: 420MB + 1.2GB, not the size they report with shared layers.
        Assert.Equal(1_620_000_000, Group(StorageService.Images).Bytes);
        Assert.Equal(800_000, Group(StorageService.Containers).Bytes);
        Assert.Equal(120_000_000, Group(StorageService.Volumes).Bytes);
        // Only the part of the build cache nothing is using.
        Assert.Equal(10_000_000_000, Group(StorageService.BuildCache).Bytes);

        var report = Report();
        Assert.Equal(report.Groups.Sum(g => g.Bytes), report.ReclaimableBytes);
        Assert.True(report.InUseBytes > report.ReclaimableBytes, "the 600GB volume in use dwarfs the rest");
    }

    [Fact]
    public void Auto_clean_leaves_data_alone_unless_it_is_told_otherwise()
    {
        Assert.DoesNotContain(StorageService.Volumes, StorageService.SafeKinds);
        Assert.Contains(StorageService.Volumes, StorageService.AllKinds);
    }

    [Theory]
    [InlineData("0B", 0L)]
    [InlineData("N/A", 0L)]
    [InlineData("", 0L)]
    [InlineData("350MB", 350_000_000L)]
    [InlineData("1.2GB", 1_200_000_000L)]
    [InlineData("119.7MB", 119_700_000L)]
    [InlineData("800kB", 800_000L)]
    [InlineData("4KiB", 4096L)]
    [InlineData("2GiB", 2147483648L)]
    public void Docker_prints_sizes_for_people_and_they_are_read_back_as_numbers(string size, long expected)
    {
        Assert.Equal(expected, StorageService.Bytes(size));
    }

    [Fact]
    public void One_label_is_picked_out_of_dockers_list()
    {
        const string labels = "com.docker.compose.project=aspireui-abc,com.docker.compose.version=2.40.3,com.docker.volume.anonymous=";
        Assert.Equal("aspireui-abc", StorageService.Label(labels, "com.docker.compose.project"));
        Assert.Equal("", StorageService.Label(labels, "com.docker.volume.anonymous"));
        Assert.Null(StorageService.Label(labels, "com.docker.compose.nothing"));
    }

    [Fact]
    public void Docker_not_answering_is_reported_rather_than_read_as_nothing_to_keep()
    {
        var report = StorageService.Classify("not json at all", [], [], _ => false);
        Assert.NotNull(report.Error);
        Assert.Empty(report.Groups);
    }
}

// A scheduled clean runs while nobody is watching, so what it takes has to be decided by a rule that
// can be read here rather than by whatever the page happened to have ticked.
public class StorageAutoCleanTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);

    private static StorageReport Report() => StorageService.Classify($$"""
        {
          "Images": [
            {"ID":"old","Repository":"acme/old","Tag":"1","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"2026-08-01 10:00:00 +0200 CEST"},
            {"ID":"fresh","Repository":"acme/fresh","Tag":"1","Size":"2GB","UniqueSize":"2GB","Containers":"0","CreatedAt":"2026-09-17 09:00:00 +0200 CEST"}
          ],
          "Containers": [
            {"ID":"oldc","Names":"old-run","Image":"acme/old:1","State":"exited","Size":"50MB","Labels":"","CreatedAt":"2026-07-01 10:00:00 +0200 CEST"}
          ],
          "Volumes": [
            {"Name":"orphan","Links":"0","Size":"5GB","Driver":"local","Labels":""}
          ],
          "BuildCache": [ {"ID":"b1","Size":"3GB","InUse":"false"} ]
        }
        """, [], [], _ => false);

    [Fact]
    public void Something_pulled_this_morning_is_left_alone()
    {
        var picked = StorageService.AutoSelection(Report(), StorageService.SafeKinds, minAgeDays: 7, Now);
        Assert.Equal(["old"], picked[StorageService.Images]);
        Assert.DoesNotContain("fresh", picked[StorageService.Images]);
    }

    [Fact]
    public void Data_is_not_touched_unless_it_was_asked_for_by_name()
    {
        var safe = StorageService.AutoSelection(Report(), StorageService.SafeKinds, 7, Now);
        Assert.False(safe.ContainsKey(StorageService.Volumes));

        var everything = StorageService.AutoSelection(Report(), StorageService.AllKinds, 7, Now);
        Assert.Equal(["orphan"], everything[StorageService.Volumes]);
    }

    [Fact]
    public void What_carries_no_age_goes_by_the_list_alone()
    {
        // The build cache is a cache and a volume has no creation time, so the age cannot speak for
        // them — a hundred-day minimum must not quietly turn the cache into something permanent.
        var picked = StorageService.AutoSelection(Report(), StorageService.SafeKinds, minAgeDays: 100, Now);
        Assert.True(picked.ContainsKey(StorageService.BuildCache));
        Assert.False(picked.ContainsKey(StorageService.Images));
    }

    [Fact]
    public void The_figure_it_reports_is_the_sum_of_what_it_picked()
    {
        var report = Report();
        var picked = StorageService.AutoSelection(report, StorageService.SafeKinds, 7, Now);
        Assert.Equal(1_000_000_000 + 50_000_000 + 3_000_000_000, StorageService.BytesOf(report, picked));
    }

    [Theory]
    [InlineData("2026-09-17 13:05:36 +0200 CEST", true)]
    [InlineData("2026-09-17T13:05:36+02:00", true)]
    [InlineData("2026-09-17 13:05:36", true)]
    [InlineData("4 days ago", false)]
    [InlineData("", false)]
    public void Dockers_stamp_is_read_where_it_can_be_and_counts_as_no_age_where_it_cannot(string stamp, bool parsed)
    {
        Assert.Equal(parsed, StorageService.When(stamp) is not null);
    }

    [Fact]
    public void An_unreadable_stamp_keeps_the_thing_rather_than_removing_it()
    {
        // Created is null then, and null means "no age to go by" — which for a kind that has ages
        // would otherwise mean "old enough", so this is the safer of the two readings.
        var report = StorageService.Classify("""
            {"Images":[{"ID":"weird","Repository":"a/b","Tag":"1","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"whenever"}],
             "Containers":[],"Volumes":[],"BuildCache":[]}
            """, [], [], _ => false);
        Assert.Null(report.Groups.Single(g => g.Kind == StorageService.Images).Items.Single().Created);
    }
}

public class StorageKindsTests
{
    [Fact]
    public void The_kinds_are_stored_as_names_not_as_whatever_a_list_prints_as()
    {
        // string.Join over a ternary of List<string> and string[] unifies to object and writes
        // "System.Collections.Generic.List`1[System.String]" into the setting, which reads back as a
        // kind nothing matches — an auto-clean that silently does nothing at all.
        Assert.Equal("images,containers", StorageService.NormaliseKinds(["images", "containers"]));
        Assert.DoesNotContain("System.", StorageService.NormaliseKinds(["images"]));
    }

    [Fact]
    public void Nothing_usable_falls_back_to_the_safe_set_rather_than_to_everything()
    {
        Assert.Equal("images,containers,buildcache", StorageService.NormaliseKinds([]));
        Assert.Equal("images,containers,buildcache", StorageService.NormaliseKinds(null));
        Assert.Equal("images,containers,buildcache", StorageService.NormaliseKinds(["nonsense", "  "]));
    }

    [Fact]
    public void A_name_it_does_not_know_is_dropped_rather_than_stored()
    {
        Assert.Equal("volumes", StorageService.NormaliseKinds([" Volumes ", "everything", "volumes"]));
    }
}

// The operator's page frees space, and an external app is not the operator's to clean up one piece at a time.
public class StorageExternalAppTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const string Base = "ax0123456789ab";
    private static readonly string Revision = new('a', 64);
    private const string OfAnother = "ax999999999999";

    private static readonly StorageExternalApps External = new(new Dictionary<string, string> { [Base] = "orders-app" }, new Dictionary<string, string?> { [Base + "-live"] = null },
        ["sha256:" + new string('b', 64), "sha256:" + new string('c', 64)], [("ax0123456789ab-live_inner", Id)]);

    // Nothing here runs and nothing is attached: as it looks while an app is stopped or between two builds.
    private static StorageReport Report(StorageExternalApps? external) => StorageService.Classify($$"""
        {
          "Images": [
            {"ID":"111111111111","Repository":"{{Base}}","Tag":"{{Revision}}","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"{{new string('b', 12)}}","Repository":"<none>","Tag":"<none>","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"sha256:{{new string('c', 64)}}","Repository":"<none>","Tag":"<none>","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"{{OfAnother}}","Repository":"{{OfAnother}}","Tag":"{{Revision}}","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"444444444444","Repository":"axon","Tag":"1","Size":"1GB","UniqueSize":"1GB","Containers":"0","CreatedAt":"2026-01-01 10:00:00 +0100 CET"}
          ],
          "Containers": [
            {"ID":"c1","Names":"{{Base}}-live-app-1","Image":"i","State":"exited","Size":"1MB","Labels":"aspireui.external={{Id}},com.docker.compose.project={{Base}}-live","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"c2","Names":"{{Base}}-builder","Image":"i","State":"created","Size":"1MB","Labels":"aspireui.external={{Id}}","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"c3","Names":"{{Base}}-proxy","Image":"i","State":"exited","Size":"1MB","Labels":"","CreatedAt":"2026-01-01 10:00:00 +0100 CET"},
            {"ID":"c4","Names":"old-test","Image":"i","State":"exited","Size":"1MB","Labels":"","CreatedAt":"2026-01-01 10:00:00 +0100 CET"}
          ],
          "Volumes": [
            {"Name":"{{Base}}-live_data","Links":"0","Size":"2GB","Driver":"local","Labels":"aspireui.external={{Id}}"},
            {"Name":"{{Base}}-preview_data","Links":"0","Size":"2GB","Driver":"local","Labels":"aspireui.external={{Id}}"},
            {"Name":"{{Base}}-cache","Links":"0","Size":"2GB","Driver":"local","Labels":""},
            {"Name":"{{OfAnother}}-live_data","Links":"0","Size":"2GB","Driver":"local","Labels":""},
            {"Name":"orphan","Links":"0","Size":"2GB","Driver":"local","Labels":""}
          ],
          "BuildCache": [ {"ID":"b1","Size":"3GB","InUse":"false"} ]
        }
        """, [], [], _ => false, external: external);

    [Fact]
    public void Storage_never_offers_what_belongs_to_an_external_app()
    {
        var report = Report(External);
        string[] Offered(string kind) => [.. report.Groups.Single(g => g.Kind == kind).Items.Select(i => i.Name)];
        Assert.Equal(["axon:1"], Offered(StorageService.Images));
        Assert.Equal(["old-test"], Offered(StorageService.Containers));
        Assert.Equal(["orphan"], Offered(StorageService.Volumes));

        // Not by a schedule that may take everything of any age either.
        var picked = StorageService.AutoSelection(report, StorageService.AllKinds, 0, DateTimeOffset.UtcNow);
        Assert.Equal(["444444444444", "all", "c4", "orphan"], picked.Values.SelectMany(v => v).Order());

        // And they are shown, with the app they belong to.
        StorageItem Kept(string name) => Assert.Single(report.InUse, i => i.Name == name);
        foreach (var name in new[] { $"{Base}:{Revision}", Base + "-live-app-1", Base + "-builder", Base + "-proxy", Base + "-live_data", Base + "-cache", Base + "-live_inner" })
            Assert.Equal((true, "orders-app", "belongs to the external app 'orders-app'"), Kept(name) is var i ? (i.InUse, i.UsedBy, i.Reason) : default);
        Assert.Equal("networks", Kept(Base + "-live_inner").Kind);
        Assert.Equal(2, report.InUse.Count(i => i.Reason == "external apps need this image"));
        // Data nobody runs any more is named as what it is, and still stays.
        Assert.Equal("data the external app 'orders-app' left when this environment was removed", Kept(Base + "-preview_data").Reason);
        Assert.Equal("data of an external app this server does not know (any more)", Kept(OfAnother + "-live_data").Reason);
        Assert.Equal("belongs to an external app this server does not know (any more)", Kept($"{OfAnother}:{Revision}").Reason);
    }

    [Fact]
    public void Data_that_cannot_be_measured_is_shown_as_that()
    {
        var report = Report(External with { Environments = new Dictionary<string, string?> { [Base + "-live"] = "The note." } });
        Assert.Equal("belongs to the external app 'orders-app'. The note.", Assert.Single(report.InUse, i => i.Name == Base + "-live_data").Reason);
        Assert.Equal("belongs to the external app 'orders-app'", Assert.Single(report.InUse, i => i.Name == Base + "-live-app-1").Reason);
    }

    // Also where nothing is known about apps: the names are enough to keep the hands off.
    [Fact]
    public void What_looks_like_an_external_app_stays_without_a_record_too()
    {
        var report = Report(null);
        Assert.DoesNotContain(report.Groups.SelectMany(g => g.Items), i => i.Name.StartsWith(Base) || i.Name.StartsWith(OfAnother));
    }

    // Their builders keep the cache in a volume of their own, and docker's cache is all this command knows.
    [Fact]
    public void Cleaning_the_build_cache_names_no_builder()
    {
        var asked = new List<string>();
        var deploy = new DeployService((_, args) => { asked.Add(args); return new("dotnet", "--version"); });
        var db = Path.Combine(Directory.CreateTempSubdirectory("aspireui-storage-").FullName, "t.db");
        var storage = new StorageService(deploy, new(db), new(db), new(db, new SecretStore(db)));

        var report = Report(External);
        Assert.Equal(1, storage.Remove(StorageService.BuildCache, ["all"], report).Removed);
        Assert.Equal(["builder prune -af"], asked);

        // The page of docker's own things has a button of its own for containers that are stopped.
        new DockerService(deploy).Prune("containers");
        Assert.Equal("container prune -f --filter label!=aspireui.external", asked[^1]);
        asked.RemoveAt(1);

        // Asked for by hand, past the page: not offered, not removed.
        foreach (var (kind, id) in new[] { (StorageService.Images, "111111111111"), (StorageService.Containers, "c2"), (StorageService.Volumes, Base + "-cache"), ("networks", Base + "-live_inner") })
            Assert.Equal(0, storage.Remove(kind, [id], report).Removed);
        Assert.Single(asked);
    }

    [Theory]
    [InlineData("image ls")]
    [InlineData("image inspect")]
    [InlineData("network ls")]
    [InlineData("nothing")]
    public void Nothing_is_offered_when_docker_does_not_say_what_external_apps_need(string silent)
    {
        var folder = Directory.CreateTempSubdirectory("aspireui-storage-").FullName;
        var file = Path.Combine(folder, "df.json");
        File.WriteAllText(file, """{"Images":[{"ID":"444444444444","Repository":"axon","Tag":"1","Size":"1GB","UniqueSize":"1GB","Containers":"0"}],"Containers":[],"Volumes":[],"BuildCache":[]}""");
        File.WriteAllText(Path.Combine(folder, "empty"), "");
        var deploy = new DeployService((_, args) =>
        {
            var says = args.StartsWith(silent) ? Path.Combine(folder, "missing") : args.StartsWith("system df -v") ? file : Path.Combine(folder, "empty");
            return OperatingSystem.IsWindows() ? new("cmd", $"/c type \"{says}\"") : new("cat", $"\"{says}\"");
        });
        var db = Path.Combine(folder, "t.db");
        var store = new ExternalAppStore(db, new SecretStore(db));
        store.SaveApp(new(ExternalAppStore.NewAppId(), store.CreateToken("orders", new(), [], null).Token.Id, "app-1", "Orders", "kim", new Dictionary<string, string>(), []));

        var report = new StorageService(deploy, new(db), new(db), store).Report();

        Assert.Equal(silent == "nothing" ? null : "docker did not say what belongs to external apps", report.Error);
        Assert.Equal(silent == "nothing" ? 1 : 0, report.Groups.Sum(g => g.Items.Count));
    }

    [Theory]
    [InlineData(true, "sha256:B\nsha256:C", 2)]
    [InlineData(true, "", 0)]
    [InlineData(false, "sha256:B\nError response from daemon: No such image: haproxy", 1)]
    [InlineData(false, "sha256:B\nCannot connect to the Docker daemon", null)]
    [InlineData(false, "", null)]
    public void Images_that_cannot_be_told_apart_are_not_guessed(bool ok, string log, int? ids)
    {
        log = log.Replace("B", new string('b', 64)).Replace("sha256:C", "sha256:" + new string('c', 64));
        Assert.Equal(ids, StorageService.ImageIds(new(ok, log))?.Count);
    }
}
