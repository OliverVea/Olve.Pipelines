using System.Security.Cryptography;
using System.Text;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Stages;

/// <summary>
/// A barrier stage of one pipeline version. <see cref="Id"/> identifies it within that version: it is derived from the
/// version and the stage's place in the manifest (<see cref="Path"/>, e.g. <c>stages[4].cases.ssh[0]</c>), so it is fixed
/// when the version is reconciled and the same in every run of the version, whatever select case the run's config picks.
/// <see cref="SystemName"/> (a slug, e.g. <c>beta</c>) is an alias of the id in commands; <see cref="DisplayName"/> is for
/// the UI and falls back to the system name.
/// </summary>
public sealed record Stage(Id<Stage> Id, string Path, string? SystemName, string? DisplayName)
{
    /// <summary>What the UI shows: the display name, else the system name, else null.</summary>
    public string? Label => DisplayName ?? SystemName;

    /// <summary>The id of the stage at <paramref name="path"/> in <paramref name="version"/>: a name-based UUID (version 5 layout over SHA-1).</summary>
    public static Id<Stage> IdOf(Id<PipelineVersion> version, string path)
    {
        Span<byte> name = stackalloc byte[16];
        version.Value.Value.TryWriteBytes(name, bigEndian: true, out _);
        var bytes = new byte[16 + Encoding.UTF8.GetByteCount(path)];
        name.CopyTo(bytes);
        Encoding.UTF8.GetBytes(path, bytes.AsSpan(16));
        var hash = SHA1.HashData(bytes);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Id<Stage>(new Id(new Guid(hash.AsSpan(0, 16), bigEndian: true)));
    }
}
