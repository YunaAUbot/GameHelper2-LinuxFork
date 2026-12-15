namespace Atlas2
{
    using System;
    using System.Text;

    internal sealed class AtlasSearch
    {
        private string query;
        internal string[] Terms { get; private set; } = [];
        internal bool Active { get; private set; }

        internal void Update(string value)
        {
            if (value == query) return;
            query = value;
            Active = !string.IsNullOrWhiteSpace(value);
            Terms = Active ? value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            for (int i = 0; i < Terms.Length; i++)
                Terms[i] = NormalizeName(Terms[i]);
        }

        internal static string NormalizeName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            value = value.Trim();
            // Names from the map database and most categories are already normalized.
            for (int i = 1; i < value.Length; i++)
            {
                if (!char.IsWhiteSpace(value[i]) || (value[i] == ' ' && value[i - 1] != ' ')) continue;
                var result = new StringBuilder(value.Length);
                result.Append(value, 0, i);
                for (; i < value.Length; i++)
                {
                    if (!char.IsWhiteSpace(value[i])) result.Append(value[i]);
                    else if (result[^1] != ' ') result.Append(' ');
                }
                return result.ToString();
            }
            return value;
        }
    }
}
