using System.Security.Cryptography;
using System.Text;
using PastFix.Core;

namespace PastFix.Storage;

/// <summary>
/// A local copy of the knowledge base as <see cref="KnowledgeStore"/> read it, so a restart doesn't have to wake the
/// database: every client's runbooks and tickets, in order, with no vectors (keyword mode only). The file carries the
/// load ID it was read under and a SHA-256 of everything before the hash; a file that fails either check is ignored.
/// Client isolation is unchanged: the file is read whole into the same <see cref="KnowledgeBase.Build"/>, which gives
/// every client its own partition behind the client guard.
/// </summary>
public static class KnowledgeSnapshot
{
    private const int Format = 1;

    private static readonly byte[] Magic = "PASTFIX-SNAPSHOT"u8.ToArray();

    /// <summary>The file name for a load: snapshot-&lt;load_id&gt;.bin.</summary>
    public static string FileName(Guid loadId) => $"snapshot-{loadId:D}.bin";

    /// <summary>The load ID in a snapshot file's name, or null when the name isn't one.</summary>
    public static Guid? LoadIdOf(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("snapshot-", StringComparison.Ordinal) && name.EndsWith(".bin", StringComparison.Ordinal)
               && Guid.TryParseExact(name["snapshot-".Length..^".bin".Length], "D", out var id)
            ? id
            : null;
    }

    /// <summary>
    /// Writes the snapshot through a temporary file that is flushed to disk and then moved into place, so a reader
    /// never sees half a file under the final name.
    /// </summary>
    /// <exception cref="ArgumentException">A client carries vectors: the snapshot is for keyword mode only.</exception>
    public static void Write(string path, Guid loadId, IReadOnlyList<ClientData> clients)
    {
        if (clients.Any(c => c.Vectors is not null))
        {
            throw new ArgumentException("The snapshot holds no vectors: read the knowledge base without a model.", nameof(clients));
        }

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Format);
            writer.Write(loadId.ToByteArray());
            WriteClients(writer, clients);
        }

        var body = buffer.ToArray();
        var tmp = path + ".tmp";
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(body);
            file.Write(SHA256.HashData(body));
            file.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// The clients in the snapshot at <paramref name="path"/>, or null when there is no file, or it is for another
    /// load, or it fails its hash, or it can't be read.
    /// </summary>
    public static IReadOnlyList<ClientData>? TryRead(string path, Guid loadId)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < Magic.Length + 4 + 16 + SHA256.HashSizeInBytes)
            {
                return null;
            }

            var body = bytes.AsSpan(0, bytes.Length - SHA256.HashSizeInBytes);
            if (!SHA256.HashData(body).AsSpan().SequenceEqual(bytes.AsSpan(body.Length)))
            {
                return null;
            }

            using var reader = new BinaryReader(new MemoryStream(bytes, 0, body.Length), Encoding.UTF8);
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != Format
                || new Guid(reader.ReadBytes(16)) != loadId)
            {
                return null;
            }

            var clients = ReadClients(reader);
            return reader.BaseStream.Position == body.Length ? clients : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or FormatException
                                       or ArgumentException)
        {
            return null;
        }
    }

    private static void WriteClients(BinaryWriter writer, IReadOnlyList<ClientData> clients)
    {
        void Text(string? value)
        {
            writer.Write(value is not null);
            writer.Write(value ?? "");
        }

        writer.Write(clients.Count);
        foreach (var client in clients)
        {
            Text(client.Info.Id);
            Text(client.Info.Name);
            Text(client.Info.Description);
            writer.Write(client.Runbooks.Count);
            foreach (var runbook in client.Runbooks)
            {
                Text(runbook.Id);
                Text(runbook.Title);
                writer.Write(runbook.Tags.Count);
                foreach (var tag in runbook.Tags)
                {
                    Text(tag);
                }

                Text(runbook.Updated);
                Text(runbook.RelativePath);
                writer.Write(runbook.Sections.Count);
                foreach (var section in runbook.Sections)
                {
                    Text(section.Heading);
                    Text(section.Slug);
                    Text(section.Text);
                }
            }

            writer.Write(client.Tickets.Count);
            foreach (var t in client.Tickets)
            {
                Text(t.TicketId);
                Text(t.Opened);
                Text(t.Title);
                Text(t.Description);
                Text(t.Resolution);
                Text(t.Category);
            }
        }
    }

    // The client ID of every runbook and ticket is the client's own, as KnowledgeStore sets it: nothing in the file
    // can move a document to another client.
    private static List<ClientData> ReadClients(BinaryReader reader)
    {
        string? Text()
        {
            var present = reader.ReadBoolean();
            var value = reader.ReadString();
            return present ? value : null;
        }

        string Required() => Text() ?? throw new FormatException("A required text is missing.");

        int Count() => reader.ReadInt32() is var n and >= 0 ? n : throw new FormatException("A negative count.");

        var clients = new List<ClientData>();
        for (var c = Count(); c > 0; c--)
        {
            var info = new ClientInfo(Required(), Required(), Text());
            var runbooks = new List<Runbook>();
            for (var r = Count(); r > 0; r--)
            {
                var id = Required();
                var title = Required();
                var tags = new List<string>();
                for (var t = Count(); t > 0; t--)
                {
                    tags.Add(Required());
                }

                var updated = Text();
                var relativePath = Required();
                var sections = new List<RunbookSection>();
                for (var s = Count(); s > 0; s--)
                {
                    sections.Add(new RunbookSection(Required(), Required(), Required()));
                }

                runbooks.Add(new Runbook(id, info.Id, title, tags, updated, relativePath, sections));
            }

            var tickets = new List<Ticket>();
            for (var t = Count(); t > 0; t--)
            {
                tickets.Add(new Ticket(Required(), info.Id, Required(), Required(), Required(), Required(), Required()));
            }

            clients.Add(new ClientData(info, runbooks, tickets, Vectors: null));
        }

        return clients;
    }
}
