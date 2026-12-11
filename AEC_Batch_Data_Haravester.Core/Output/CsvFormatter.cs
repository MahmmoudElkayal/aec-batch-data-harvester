using System;
using System.Buffers;
using System.Globalization;
using System.Linq;
using System.Text;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// The CSV schema, in one place.
    ///
    /// Before this, the header was a string array and each row was a hand-written
    /// <c>string.Join</c> listing the same values in the same order - two lists to keep in
    /// step by hand. Here the header and the values come from the same array of column
    /// definitions, so a column cannot be added to one and forgotten in the other, and
    /// adding a column is a one-line edit.
    ///
    /// Text columns go through <see cref="ExcelGuard"/> and quoting; numeric columns do
    /// neither. That split is what makes the opt-in Excel guard safe: a negative
    /// coordinate must never gain an apostrophe, because then it is no longer a number.
    /// </summary>
    public sealed class CsvFormatter
    {
        private const string NumericFormat = "0.000";

        // One allocation for the life of the process. The previous version allocated a
        // four-element array on every cell, which is 6,748 wasted arrays per run.
        private static readonly SearchValues<char> QuotingSpecials =
            SearchValues.Create(",\"\r\n");

        private readonly bool _excelSafe;

        private static readonly (string Header, Func<HarvestRow, string> Get, bool Text)[] Columns =
        {
            ("Drawing",         r => r.Drawing,         true),
            ("Space",           r => r.Space,           true),
            ("EntityType",      r => r.EntityType,      true),
            ("Name",            r => r.Name,            true),
            ("BlockDefinition", r => r.BlockDefinition, true),
            ("Layer",           r => r.Layer,           true),
            ("Handle",          r => r.Handle,          true),
            ("Container",       r => r.Container,       true),
            ("Depth",           r => r.Depth.ToString(CultureInfo.InvariantCulture), false),
            ("IsXref",          r => r.IsXref ? "1" : "0", false),
            ("X",               r => Number(r.X),       false),
            ("Y",               r => Number(r.Y),       false),
            ("Z",               r => Number(r.Z),       false),
            ("Length",          r => Number(r.Length),  false),
            ("Area",            r => Number(r.Area),    false),
            ("Unit",            r => r.Unit,            true),
            ("UnitCode",        r => r.UnitCode.ToString(CultureInfo.InvariantCulture), false)
        };

        public CsvFormatter(bool excelSafe = false)
        {
            _excelSafe = excelSafe;
            Header = string.Join(",", Columns.Select(c => c.Header));
        }

        public string Header { get; }

        public string Row(HarvestRow row)
        {
            return FormatRow(row, Columns, _excelSafe);
        }

        internal static string FormatRow<T>(
            T item,
            (string Header, Func<T, string> Get, bool Text)[] columns,
            bool excelSafe)
        {
            // One pass, one builder. Enumerable.Select plus string.Join allocated an
            // iterator, a string per cell and an array per row; on a large drawing that is
            // millions of short-lived objects for no extra clarity.
            var sb = new StringBuilder(256);
            for (int i = 0; i < columns.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(FormatCell(columns[i].Get(item), columns[i].Text, excelSafe));
            }

            return sb.ToString();
        }

        internal static string JoinHeaders<T>(
            (string Header, Func<T, string> Get, bool Text)[] columns)
        {
            return string.Join(",", columns.Select(c => c.Header));
        }

        internal static string[] ExtractColumnNames<T>(
            (string Header, Func<T, string> Get, bool Text)[] columns)
        {
            return columns.Select(c => c.Header).ToArray();
        }

        /// <summary>Column names, for tests and documentation.</summary>
        public static string[] ColumnNames()
        {
            return Columns.Select(c => c.Header).ToArray();
        }

        internal static string Number(double? value)
        {
            if (!value.HasValue)
            {
                return string.Empty;
            }

            double v = value.Value;

            // NaN and the infinities have no CSV representation a reader can use, and
            // "NaN"/"Infinity" in a numeric column would poison downstream arithmetic.
            if (!double.IsFinite(v))
            {
                return string.Empty;
            }

            // -0.0 otherwise formats as "-0.000", which looks like a measurement when it
            // is really zero.
            if (v == 0.0)
            {
                v = 0.0;
            }

            return v.ToString(NumericFormat, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Makes a value safe for a single CSV record by writing line breaks as the two
        /// literal characters <c>\n</c>.
        ///
        /// Multi-line attribute values and DBText strings are legal in a drawing and would
        /// otherwise put a raw newline inside a field. Quoting handles that correctly by
        /// RFC 4180, but every consumer of these files - including the supervisor's
        /// row-count check - then has to parse CSV to count rows. Flattening keeps one
        /// record per line, and keeps <see cref="Escape"/> itself a pure RFC 4180
        /// implementation.
        /// </summary>
        internal static string Flatten(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value;
            }

            if (value.AsSpan().IndexOfAny('\r', '\n') < 0)
            {
                return value;
            }

            var sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\r')
                {
                    if (i + 1 < value.Length && value[i + 1] == '\n')
                    {
                        i++;
                    }

                    sb.Append('\\').Append('n');
                }
                else if (c == '\n')
                {
                    sb.Append('\\').Append('n');
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        /// <summary>Minimal RFC 4180 quoting for values that contain , or " or a newline.</summary>
        internal static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            bool mustQuote = value.AsSpan().IndexOfAny(QuotingSpecials) >= 0;
            return mustQuote
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }

        /// <summary>
        /// Excel interprets a leading = + - @ or tab as the start of a formula, and it
        /// ignores leading whitespace when it decides - so "  =1+1" is a formula too.
        /// Prefixing an apostrophe forces text. Off by default: "+", "-" and "@" are legal
        /// leading characters of a layer name, so this changes real data when it fires.
        /// </summary>
        internal static string ExcelGuard(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value;
            }

            // A leading tab is itself the risky character: Excel drops it and reads what
            // follows as a formula, and it would also break the field's alignment.
            if (value[0] == '\t')
            {
                return "'" + value;
            }

            int firstNonWhitespace = 0;
            while (firstNonWhitespace < value.Length && char.IsWhiteSpace(value[firstNonWhitespace]))
            {
                firstNonWhitespace++;
            }

            if (firstNonWhitespace == value.Length)
            {
                return value;
            }

            char first = value[firstNonWhitespace];
            if (first == '=' || first == '+' || first == '-' || first == '@')
            {
                return "'" + value;
            }

            return value;
        }

        internal static string FormatCell(string value, bool text, bool excelSafe)
        {
            if (!text)
            {
                return value;
            }

            // Flatten before guarding so a value whose newline was hiding the first
            // character is guarded on the character a reader will actually see first.
            string flattened = Flatten(value);
            return Escape(excelSafe ? ExcelGuard(flattened) : flattened);
        }
    }
}
