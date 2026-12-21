using System.Text.Json.Nodes;
using RingControl.Core.Models;
using RingControl.Core.Nvr;
using RingControl.Core.Platform;

namespace RingControl.Core.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ringcontrol-tests-" + Guid.NewGuid().ToString("N"));

    public StorageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Ignore.
        }
    }

    private NvrClip CreateClip(NvrStorage storage, DateTimeOffset startedAt, int bytes = 1000,
        RecordingTrigger trigger = RecordingTrigger.Motion, bool complete = true)
    {
        var path = storage.CreateClipPath(42, "Front Door", startedAt, trigger);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, startedAt.UtcDateTime);

        var clip = new NvrClip
        {
            FilePath = path,
            DeviceId = 42,
            DeviceName = "Front Door",
            StartedAt = startedAt,
            EndedAt = startedAt.AddSeconds(30),
            DurationSeconds = 30,
            Bytes = bytes,
            Trigger = trigger,
            Complete = complete,
        };

        clip.Save();
        return clip;
    }

    [Fact]
    public void Lists_clips_at_their_real_location_after_the_folder_moved()
    {
        var oldRoot = Path.Combine(_root, "old");
        var storage = new NvrStorage(oldRoot);
        CreateClip(storage, DateTimeOffset.Now.AddHours(-1));

        var newRoot = Path.Combine(_root, "new");
        Directory.Move(oldRoot, newRoot);

        var clip = Assert.Single(new NvrStorage(newRoot).ListClips());
        Assert.StartsWith(newRoot, clip.FilePath);
        Assert.True(File.Exists(clip.FilePath));
    }

    [Fact]
    public void Retention_deletes_old_clips_and_keeps_recent_and_active_ones()
    {
        var storage = new NvrStorage(_root);
        var old = CreateClip(storage, DateTimeOffset.Now.AddDays(-10));
        var oldButActive = CreateClip(storage, DateTimeOffset.Now.AddDays(-9), trigger: RecordingTrigger.Ding);
        var recent = CreateClip(storage, DateTimeOffset.Now.AddHours(-2));

        var options = new NvrOptions { RootFolder = _root, RetentionDays = 7, MaxStorageBytes = 0 };
        var removed = storage.EnforceRetention(options, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { oldButActive.FilePath });

        Assert.Equal(1, removed);
        Assert.False(File.Exists(old.FilePath));
        Assert.False(File.Exists(Path.ChangeExtension(old.FilePath, ".json")));
        Assert.True(File.Exists(oldButActive.FilePath));
        Assert.True(File.Exists(recent.FilePath));
    }

    [Fact]
    public void Retention_respects_the_quota_by_deleting_the_oldest_first()
    {
        var storage = new NvrStorage(_root);
        var first = CreateClip(storage, DateTimeOffset.Now.AddHours(-3), bytes: 4000);
        var second = CreateClip(storage, DateTimeOffset.Now.AddHours(-2), bytes: 4000, trigger: RecordingTrigger.Ding);
        var third = CreateClip(storage, DateTimeOffset.Now.AddHours(-1), bytes: 4000, trigger: RecordingTrigger.Manual);

        var options = new NvrOptions { RootFolder = _root, RetentionDays = 0, MaxStorageBytes = 9000 };
        Assert.Equal(1, storage.EnforceRetention(options));

        Assert.False(File.Exists(first.FilePath));
        Assert.True(File.Exists(second.FilePath));
        Assert.True(File.Exists(third.FilePath));
    }

    [Fact]
    public void Retention_leaves_a_clip_that_another_process_is_still_writing()
    {
        var storage = new NvrStorage(_root);
        var writing = CreateClip(storage, DateTimeOffset.Now.AddDays(-30), complete: false);
        File.SetLastWriteTimeUtc(writing.FilePath, DateTime.UtcNow);

        var options = new NvrOptions { RootFolder = _root, RetentionDays = 1, MaxStorageBytes = 0 };
        Assert.Equal(0, storage.EnforceRetention(options));
        Assert.True(File.Exists(writing.FilePath));
    }

    [Fact]
    public void A_clip_without_metadata_is_rebuilt_from_its_name()
    {
        var storage = new NvrStorage(_root);
        var clip = CreateClip(storage, DateTimeOffset.Now.AddMinutes(-5), trigger: RecordingTrigger.Ding);
        File.Delete(Path.ChangeExtension(clip.FilePath, ".json"));

        var listed = Assert.Single(storage.ListClips());
        Assert.Equal(RecordingTrigger.Ding, listed.Trigger);
        Assert.Equal(42, listed.DeviceId);
    }

    [Fact]
    public void Atomic_writes_replace_the_file_and_leave_no_temporary_files()
    {
        var path = Path.Combine(_root, "sub", "settings.json");
        AtomicFile.WriteAllText(path, "first");
        AtomicFile.WriteAllText(path, "second", ownerOnly: true);

        Assert.Equal("second", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void Options_are_normalized_to_safe_values()
    {
        var options = new NvrOptions { RetentionDays = -5, MaxStorageBytes = -1 };
        options.Normalize();

        Assert.Equal(0, options.RetentionDays);
        Assert.Equal(0, options.MaxStorageBytes);
    }

    [Theory]
    [InlineData(1_700_000_000L)]
    [InlineData(1_700_000_000_000L)]
    public void Dates_in_seconds_or_milliseconds_are_read_the_same(long value)
    {
        var node = new JsonObject { ["created_at"] = value };
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), node.Date("created_at"));
    }

    [Fact]
    public void Out_of_range_dates_are_ignored()
    {
        var node = new JsonObject { ["created_at"] = long.MaxValue };
        Assert.Null(node.Date("created_at"));
    }
}
