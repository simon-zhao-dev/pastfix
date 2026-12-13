using System.Text;

namespace PastFix.Core.Loading;

/// <summary>
/// Reads a client's tickets.csv. Handles quoted fields, commas and line breaks inside quotes.
/// Required columns: ticket_id, opened, title, description, resolution, category.
/// The client comes from the folder name, never from the file, so a stray row can't leak across clients.
/// </summary>
public static class TicketCsvParser
{
    private static readonly string[] RequiredColumns =
        ["ticket_id", "opened", "title", "description", "resolution", "category"];

    public static IReadOnlyList<Ticket> Parse(string content, string clientId)
    {
        var rows = ReadRows(content);
        if (rows.Count == 0)
        {
            return [];
        }

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        foreach (var column in RequiredColumns)
        {
            if (!header.Contains(column))
            {
                throw new FormatException($"tickets.csv for '{clientId}' is missing the '{column}' column.");
            }
        }

        int Col(string name) => header.IndexOf(name);
        var tickets = new List<Ticket>();

        foreach (var row in rows.Skip(1))
        {
            if (row.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            string Get(string name)
            {
                var index = Col(name);
                return index < row.Count ? row[index].Trim() : string.Empty;
            }

            tickets.Add(new Ticket(
                Get("ticket_id"),
                clientId,
                Get("opened"),
                Get("title"),
                Get("description"),
                Get("resolution"),
                Get("category")));
        }

        return tickets;
    }

    public static List<List<string>> ReadRows(string content)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = [];
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }
}
