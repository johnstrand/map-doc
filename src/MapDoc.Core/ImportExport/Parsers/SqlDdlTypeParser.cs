using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class SqlDdlTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.SqlDdl;

    [GeneratedRegex(@"\bCREATE\s+(?:TEMP(?:ORARY)?\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?((?:[""`\[\w\]]+\.)?[""`\[\w\]]+)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTableRegex();

    [GeneratedRegex(@"^(?:CONSTRAINT|PRIMARY\s+KEY|FOREIGN\s+KEY|UNIQUE|CHECK|INDEX|KEY|FULLTEXT|SPATIAL|EXCLUDE|LIKE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TableConstraintRegex();

    [GeneratedRegex(@"\bCOMMENT\s+'((?:''|[^'])*)'", RegexOptions.IgnoreCase)]
    private static partial Regex MysqlCommentRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var generated = new List<TypeDefinition>();
        int pos = 0;

        while (pos < code.Length)
        {
            var m = CreateTableRegex().Match(code, pos);
            if (!m.Success) break;

            int openParen = m.Index + m.Length - 1;
            int closeParen = CodeImportHelpers.FindMatchingDelimiter(code, openParen, '(', ')', supportHashComments: false, supportSqlComments: true);
            if (closeParen < 0)
            {
                pos = openParen + 1;
                continue;
            }

            var rawTableIdent = m.Groups[1].Value.Trim();
            var (derivedSchema, tableName) = SplitSchemaAndTable(rawTableIdent);
            var effectiveNs = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, derivedSchema);
            var tableDoc = CodeImportHelpers.ExtractLeadingComment(code, m.Index);

            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = CodeImportHelpers.EnsureUniqueName(tableName, generated),
                Namespace = effectiveNs,
                Description = tableDoc
            };
            generated.Add(typeDef);

            var columnsBlock = code[(openParen + 1)..closeParen];
            var items = SplitSqlColumnItemsPreservingTrailingComments(columnsBlock);

            foreach (var rawItem in items)
            {
                var colProp = ParseColumnDefinition(rawItem, typeDef.Id);
                if (colProp is not null)
                {
                    typeDef.Properties.Add(colProp);
                }
            }

            pos = closeParen + 1;
        }

        if (generated.Count == 0)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.SqlDdl,
                ErrorMessage = "No SQL CREATE TABLE statements were found."
            };
        }

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.SqlDdl,
            DetectedMode = "SQL DDL",
            GeneratedTypes = generated
        };
    }

    private static PropertyDefinition? ParseColumnDefinition(string rawItem, Guid ownerTypeId)
    {
        // Extract trailing `-- comment` before stripping comments
        var commentText = ExtractInlineSqlComment(rawItem);
        var clean = CodeImportHelpers.StripComments(rawItem, stripHash: false, stripSql: true).Trim();
        if (string.IsNullOrWhiteSpace(clean)) return null;
        if (TableConstraintRegex().IsMatch(clean)) return null;

        var mysqlComment = MysqlCommentRegex().Match(clean);
        if (mysqlComment.Success && string.IsNullOrWhiteSpace(commentText))
        {
            commentText = mysqlComment.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
        }

        // First token is column name (possibly quoted with [...], "...", `...`)
        var nameMatch = Regex.Match(clean, @"^\s*(""[^""]+""|`[^`]+`|\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_$]*)\s+(.+)$", RegexOptions.Singleline);
        if (!nameMatch.Success) return null;

        var colName = UnquoteSqlIdentifier(nameMatch.Groups[1].Value);
        var rest = nameMatch.Groups[2].Value.Trim();

        // Extract SQL type expression (handles parentheses like DECIMAL(18,2), two-word types like DOUBLE PRECISION, TIMESTAMP WITH TIME ZONE, and [] arrays)
        var sqlTypeStr = ExtractSqlTypeToken(rest);
        if (string.IsNullOrWhiteSpace(sqlTypeStr)) return null;

        bool isNotNull = Regex.IsMatch(rest, @"\bNOT\s+NULL\b", RegexOptions.IgnoreCase) ||
                         Regex.IsMatch(rest, @"\bPRIMARY\s+KEY\b", RegexOptions.IgnoreCase);
        bool hasDefault = Regex.IsMatch(rest, @"\bDEFAULT\b", RegexOptions.IgnoreCase);

        var descriptor = MapSqlType(sqlTypeStr);
        var prop = new PropertyDefinition
        {
            Id = Guid.NewGuid(),
            OwnerTypeId = ownerTypeId,
            Name = colName,
            Description = commentText,
            Type = descriptor,
            IsNullable = !isNotNull,
            IsOptional = hasDefault
        };
        prop.SyncReferencedType();
        return prop;
    }

    private static string ExtractSqlTypeToken(string rest)
    {
        // Match base type word, optional multi-word qualifiers, optional (p,s), optional []
        var m = Regex.Match(
            rest,
            @"^([A-Za-z_][A-Za-z0-9_]*(?:\s+(?:PRECISION|VARYING|WITH\s+TIME\s+ZONE|WITHOUT\s+TIME\s+ZONE|WITH\s+LOCAL\s+TIME\s+ZONE))?(?:\s*\([^)]*\))?(?:\s*(?:WITH\s+TIME\s+ZONE|WITHOUT\s+TIME\s+ZONE))?(?:\s*\[\s*\])?)",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    private static TypeDescriptor MapSqlType(string rawSqlType)
    {
        var t = rawSqlType.Trim();
        bool isArray = t.EndsWith("[]", StringComparison.Ordinal) || Regex.IsMatch(t, @"\[\s*\]$");
        if (isArray)
        {
            var inner = Regex.Replace(t, @"\[\s*\]$", string.Empty).Trim();
            return TypeDescriptor.ArrayOf(MapSqlType(inner));
        }

        // Strip precision/scale e.g. DECIMAL(18, 2) -> DECIMAL
        var baseName = Regex.Replace(t, @"\([^)]*\)", string.Empty).Trim();
        baseName = Regex.Replace(baseName, @"\s+", " ").ToUpperInvariant();

        return baseName switch
        {
            "UNIQUEIDENTIFIER" or "UUID" => TypeDescriptor.ScalarString(StringSubtype.Uuid),
            "DATE" => TypeDescriptor.ScalarString(StringSubtype.Date),
            "TIME" or "TIME WITH TIME ZONE" or "TIME WITHOUT TIME ZONE" or "TIMETZ" => TypeDescriptor.ScalarString(StringSubtype.Time),
            "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "DATETIMEOFFSET" or "TIMESTAMP"
                or "TIMESTAMP WITH TIME ZONE" or "TIMESTAMP WITHOUT TIME ZONE"
                or "TIMESTAMP WITH LOCAL TIME ZONE" or "TIMESTAMPTZ" => TypeDescriptor.ScalarString(StringSubtype.DateTime),
            "INTERVAL" => TypeDescriptor.ScalarString(StringSubtype.Duration),
            "BIT" or "BOOL" or "BOOLEAN" => TypeDescriptor.ScalarBoolean(),
            "TINYINT" or "SMALLINT" or "INT" or "INTEGER" or "MEDIUMINT" or "INT2" or "INT4" or "SERIAL" or "SMALLSERIAL"
                => TypeDescriptor.ScalarNumber(NumberSubtype.Int32),
            "BIGINT" or "INT8" or "BIGSERIAL" => TypeDescriptor.ScalarNumber(NumberSubtype.Int64),
            "REAL" or "FLOAT4" => TypeDescriptor.ScalarNumber(NumberSubtype.Float),
            "FLOAT" or "DOUBLE" or "DOUBLE PRECISION" or "FLOAT8" => TypeDescriptor.ScalarNumber(NumberSubtype.Double),
            "DECIMAL" or "NUMERIC" or "MONEY" or "SMALLMONEY" or "NUMBER" => TypeDescriptor.ScalarNumber(NumberSubtype.Decimal),
            "BINARY" or "VARBINARY" or "IMAGE" or "BYTEA" or "BLOB" or "LONGBLOB" or "MEDIUMBLOB" or "TINYBLOB"
                => TypeDescriptor.ScalarString(StringSubtype.Base64),
            "JSON" or "JSONB" => TypeDescriptor.ObjectOf(null),
            _ => TypeDescriptor.ScalarString()
        };
    }

    private static (string Schema, string Table) SplitSchemaAndTable(string ident)
    {
        var parts = ident.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(UnquoteSqlIdentifier)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        if (parts.Count >= 2)
        {
            return (parts[^2], parts[^1]);
        }
        return (string.Empty, parts.FirstOrDefault() ?? "TableType");
    }

    private static string UnquoteSqlIdentifier(string raw)
    {
        var t = raw.Trim();
        if (t.Length >= 2)
        {
            if ((t.StartsWith('[') && t.EndsWith(']')) ||
                (t.StartsWith('"') && t.EndsWith('"')) ||
                (t.StartsWith('`') && t.EndsWith('`')))
            {
                return t[1..^1].Trim();
            }
        }
        return t;
    }

    private static string ExtractInlineSqlComment(string raw)
    {
        int idx = -1;
        bool inSingleQuote = false;
        for (int i = 0; i < raw.Length - 1; i++)
        {
            if (raw[i] == '\'')
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }
            if (!inSingleQuote && raw[i] == '-' && raw[i + 1] == '-')
            {
                idx = i + 2;
                break;
            }
        }
        return idx >= 0 ? raw[idx..].Trim() : string.Empty;
    }

    private static List<string> SplitSqlColumnItemsPreservingTrailingComments(string columnsBlock)
    {
        var items = CodeImportHelpers.SplitTopLevel(columnsBlock, ',', ignoreAngleBrackets: true);
        for (int i = 0; i < items.Count - 1; i++)
        {
            // If the next item starts with an inline `-- comment` on the same line right after the comma,
            // move that leading `-- comment` back to the item before the comma.
            var next = items[i + 1];
            var leadingWs = next.Length - next.TrimStart(' ', '\t').Length;
            if (leadingWs < next.Length - 1 && next[leadingWs] == '-' && next[leadingWs + 1] == '-')
            {
                int nl = next.IndexOf('\n', leadingWs);
                var commentPart = nl >= 0 ? next[leadingWs..nl] : next[leadingWs..];
                items[i] = $"{items[i]} {commentPart.Trim()}";
                items[i + 1] = nl >= 0 ? next[(nl + 1)..] : string.Empty;
            }
        }
        return items;
    }
}
