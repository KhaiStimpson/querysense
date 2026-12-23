using System;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace SqlLense.CodeFixes
{
    /// <summary>Maps C# types and ADO.NET <c>SqlDbType</c>/<c>DbType</c> names to T-SQL type names.</summary>
    internal static class SqlTypeMapper
    {
        /// <summary>The SQL type a value of <paramref name="type"/> is sent as, or null when unknown.</summary>
        public static string? FromClrType(ITypeSymbol? type, out bool isList)
        {
            isList = false;
            if (type == null || type.TypeKind == TypeKind.Error)
            {
                return null;
            }

            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
            {
                type = underlying;
            }

            if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
            {
                return "varbinary(max)";
            }

            switch (type.SpecialType)
            {
                case SpecialType.System_String: return "nvarchar(4000)";
                case SpecialType.System_Char: return "nchar(1)";
                case SpecialType.System_Boolean: return "bit";
                case SpecialType.System_Byte: return "tinyint";
                case SpecialType.System_SByte: return "smallint";
                case SpecialType.System_Int16: return "smallint";
                case SpecialType.System_UInt16: return "int";
                case SpecialType.System_Int32: return "int";
                case SpecialType.System_UInt32: return "bigint";
                case SpecialType.System_Int64: return "bigint";
                case SpecialType.System_UInt64: return "decimal(20,0)";
                case SpecialType.System_Single: return "real";
                case SpecialType.System_Double: return "float";
                case SpecialType.System_Decimal: return "decimal(18,4)";
                case SpecialType.System_DateTime: return "datetime2";
            }

            switch (type.ToDisplayString())
            {
                case "System.Guid": return "uniqueidentifier";
                case "System.DateTimeOffset": return "datetimeoffset";
                case "System.TimeSpan": return "time";
                case "System.DateOnly": return "date";
                case "System.TimeOnly": return "time";
                case "Dapper.DbString": return "nvarchar(4000)";
                case "System.Xml.Linq.XElement": return "xml";
            }

            if (type.SpecialType != SpecialType.System_Object && ElementTypeOf(type) is { } element)
            {
                isList = true;
                return FromClrType(element, out _);
            }

            return null;
        }

        /// <summary>The usual <c>decimal(18,4)</c>, or a wider type when that would round or overflow.</summary>
        public static string FromDecimal(decimal value)
        {
            int scale = (decimal.GetBits(value)[3] >> 16) & 0xFF;
            return scale <= 4 && Math.Abs(value) < 1e14m ? "decimal(18,4)" : "decimal(38," + scale.ToString(CultureInfo.InvariantCulture) + ")";
        }

        /// <summary><c>SqlDbType.NVarChar</c> with size 50 becomes <c>nvarchar(50)</c>; a size of -1 means max.</summary>
        public static string? FromSqlDbType(string name, int? size)
        {
            switch (name)
            {
                case "BigInt": return "bigint";
                case "Bit": return "bit";
                case "Int": return "int";
                case "SmallInt": return "smallint";
                case "TinyInt": return "tinyint";
                case "Real": return "real";
                case "Float": return "float";
                case "Decimal": return "decimal(18,4)";
                case "Money": return "money";
                case "SmallMoney": return "smallmoney";
                case "Date": return "date";
                case "Time": return "time";
                case "DateTime": return "datetime";
                case "DateTime2": return "datetime2";
                case "SmallDateTime": return "smalldatetime";
                case "DateTimeOffset": return "datetimeoffset";
                case "UniqueIdentifier": return "uniqueidentifier";
                case "Xml": return "xml";
                case "Variant": return "sql_variant";
                case "Timestamp": return "rowversion";
                case "Text": return "varchar(max)"; // text, ntext and image are not allowed for variables
                case "NText": return "nvarchar(max)";
                case "Image": return "varbinary(max)";
                case "Char": return Sized("char", size, 1);
                case "NChar": return Sized("nchar", size, 1);
                case "VarChar": return Sized("varchar", size, 8000);
                case "NVarChar": return Sized("nvarchar", size, 4000);
                case "Binary": return Sized("binary", size, 1);
                case "VarBinary": return Sized("varbinary", size, 8000);
                default: return null;
            }
        }

        /// <summary><c>DbType.String</c> with size 50 becomes <c>nvarchar(50)</c>.</summary>
        public static string? FromDbType(string name, int? size)
        {
            switch (name)
            {
                case "AnsiString": return Sized("varchar", size, 8000);
                case "AnsiStringFixedLength": return Sized("char", size, 1);
                case "String": return Sized("nvarchar", size, 4000);
                case "StringFixedLength": return Sized("nchar", size, 1);
                case "Binary": return Sized("varbinary", size, 8000);
                case "Boolean": return "bit";
                case "Byte": return "tinyint";
                case "Int16": return "smallint";
                case "Int32": return "int";
                case "Int64": return "bigint";
                case "Single": return "real";
                case "Double": return "float";
                case "Decimal": return "decimal(18,4)";
                case "Currency": return "money";
                case "Date": return "date";
                case "Time": return "time";
                case "DateTime": return "datetime";
                case "DateTime2": return "datetime2";
                case "DateTimeOffset": return "datetimeoffset";
                case "Guid": return "uniqueidentifier";
                case "Xml": return "xml";
                case "Object": return "sql_variant";
                default: return null;
            }
        }

        /// <summary>A C# constant as a T-SQL literal, or null when it has no simple literal form.</summary>
        public static string? ToSqlLiteral(object? value)
        {
            switch (value)
            {
                case null: return "NULL";
                case bool b: return b ? "1" : "0";
                case string s: return "N'" + s.Replace("'", "''") + "'";
                case char c: return "N'" + (c == '\'' ? "''" : c.ToString()) + "'";
                case float f: return f.ToString("R", CultureInfo.InvariantCulture);
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
                case IFormattable number when value is byte or sbyte or short or ushort or int or uint or long or ulong or decimal:
                    return number.ToString(null, CultureInfo.InvariantCulture);
                default: return null;
            }
        }

        private static string Sized(string type, int? size, int defaultSize)
        {
            int longest = type[0] == 'n' ? 4000 : 8000;
            if (size == -1 || size > longest)
            {
                // Only the var types have a max.
                return type.Replace("var", string.Empty).Replace("char", "varchar").Replace("binary", "varbinary") + "(max)";
            }

            return type + "(" + (size is > 0 ? size.Value : defaultSize).ToString(CultureInfo.InvariantCulture) + ")";
        }

        private static ITypeSymbol? ElementTypeOf(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol array)
            {
                return array.ElementType;
            }

            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T } enumerable)
            {
                return enumerable.TypeArguments[0];
            }

            foreach (INamedTypeSymbol candidate in type.AllInterfaces)
            {
                if (candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
                {
                    return candidate.TypeArguments[0];
                }
            }

            return null;
        }
    }
}
