using Microsoft.Data.Sqlite;

namespace NotPad.Core.Data;

/// <summary>What went wrong in the store, at the granularity the user can act on.</summary>
/// <remarks>
/// <para>
/// The dialog layer branches on this to say something useful. "The database is locked, another
/// copy of NotPad may be running" is actionable; "SQLite Error 5: 'database is locked'" is
/// not. Every member below corresponds to a row in the failure-modes table with a defined
/// behaviour.
/// </para>
/// </remarks>
internal enum DataStoreFailure
{
    /// <summary>Nothing more specific could be determined. The message carries the provider text.</summary>
    Unknown = 0,

    /// <summary>Still busy after the five-second <c>busy_timeout</c>. Usually a second instance.</summary>
    Locked = 1,

    /// <summary>The file is not a database, or its pages are damaged. Never deleted silently.</summary>
    Corrupt = 2,

    /// <summary>The volume is full. Nothing was written.</summary>
    DiskFull = 3,

    /// <summary>The file or its folder cannot be written to.</summary>
    ReadOnly = 4,

    /// <summary>The database was written by a newer build of the app. Refuse rather than migrate downward.</summary>
    SchemaTooNew = 5,

    /// <summary>A write would have broken a UNIQUE index. Nothing was written; a repository maps it to its own outcome.</summary>
    Duplicate = 6
}

/// <summary>Wraps a provider failure so no layer above <c>Core/Data</c> ever sees a SQLite type.</summary>
/// <remarks>
/// <para>
/// <b>Why wrap at all.</b> Leaking <see cref="SqliteException"/> upward would let the ViewModels
/// and dialogs grow knowledge of SQLite result codes, and would make swapping the store — or
/// even just adding a retry — a change that touches the UI. The <c>From</c> overloads below are
/// the only place in the codebase that knows what a SQLite result code means.
/// </para>
/// </remarks>
internal sealed class DataStoreException(DataStoreFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    private const int SQLITE_BUSY = 5;
    private const int SQLITE_LOCKED = 6;
    private const int SQLITE_READONLY = 8;
    private const int SQLITE_FULL = 13;
    private const int SQLITE_CORRUPT = 11;
    private const int SQLITE_NOTADB = 26;
    private const int SQLITE_CANTOPEN = 14;
    private const int SQLITE_PERM = 3;
    private const int SQLITE_INTERRUPT = 9;
    private const int SQLITE_CONSTRAINT_UNIQUE = 2067;

    /// <summary>Windows <c>ERROR_DISK_FULL</c> and <c>ERROR_HANDLE_DISK_FULL</c> as HRESULTs.</summary>
    private const int HRESULT_DISK_FULL = unchecked((int)0x80070070);
    private const int HRESULT_HANDLE_DISK_FULL = unchecked((int)0x80070027);

    /// <summary>POSIX <c>ENOSPC</c>, which .NET surfaces as a raw errno in <see cref="Exception.HResult"/>.</summary>
    private const int ERRNO_NO_SPACE_LEFT = 28;

    public DataStoreFailure Failure { get; } = failure;

    /// <summary>Classifies a provider exception. Never returns null and never rethrows.</summary>
    internal static DataStoreException From(SqliteException exception)
    {
        // SqliteErrorCode carries the primary result code; extended codes are in the low 8 bits of
        // SqliteExtendedErrorCode, so masking is how a SQLITE_READONLY_DIRECTORY still reads as
        // SQLITE_READONLY here.
        if (IsUniqueViolation(exception))
        {
            return new DataStoreException(DataStoreFailure.Duplicate, DescribeFailure(DataStoreFailure.Duplicate, exception.Message), exception);
        }

        var primary = exception.SqliteErrorCode;
        if (primary == 0)
        {
            primary = exception.SqliteExtendedErrorCode & 0xFF;
        }

        var failure = primary switch
        {
            SQLITE_BUSY or SQLITE_LOCKED => DataStoreFailure.Locked,
            SQLITE_CORRUPT or SQLITE_NOTADB => DataStoreFailure.Corrupt,
            SQLITE_FULL => DataStoreFailure.DiskFull,
            SQLITE_READONLY or SQLITE_PERM or SQLITE_CANTOPEN => DataStoreFailure.ReadOnly,
            _ => DataStoreFailure.Unknown
        };

        return new DataStoreException(failure, DescribeFailure(failure, exception.Message), exception);
    }

    /// <summary>Classifies a filesystem exception raised while probing or writing the data folder.</summary>
    internal static DataStoreException From(IOException exception)
    {
        var failure = IsDiskFull(exception) ? DataStoreFailure.DiskFull : DataStoreFailure.ReadOnly;
        return new DataStoreException(failure, DescribeFailure(failure, exception.Message), exception);
    }

    /// <summary>True when the statement was stopped by <c>sqlite3_interrupt</c>.</summary>
    internal static bool IsInterrupt(SqliteException exception) => exception.SqliteErrorCode == SQLITE_INTERRUPT;

    /// <summary>True when a write broke a UNIQUE index (not a primary key, which is a different extended code).</summary>
    private static bool IsUniqueViolation(SqliteException exception) =>
        exception.SqliteExtendedErrorCode == SQLITE_CONSTRAINT_UNIQUE;

    internal static bool IsDiskFull(IOException exception) =>
        exception.HResult is HRESULT_DISK_FULL or HRESULT_HANDLE_DISK_FULL or ERRNO_NO_SPACE_LEFT;

    private static string DescribeFailure(DataStoreFailure failure, string providerMessage) => failure switch
    {
        DataStoreFailure.Locked =>
            $"The notes database is in use and did not become available. Another copy of {AppConstants.APP_NAME} may be running. ({providerMessage})",
        DataStoreFailure.Corrupt =>
            $"The notes database could not be read and appears to be damaged. It has not been modified. ({providerMessage})",
        DataStoreFailure.DiskFull =>
            $"There is not enough free disk space to write to the notes database. Nothing was saved. ({providerMessage})",
        DataStoreFailure.ReadOnly =>
            $"The notes database or its folder cannot be written to. ({providerMessage})",
        DataStoreFailure.SchemaTooNew =>
            $"The notes database was written by a newer version of {AppConstants.APP_NAME}. ({providerMessage})",
        DataStoreFailure.Duplicate =>
            $"That value is already in use. Nothing was saved. ({providerMessage})",
        _ => $"The notes database could not be used. ({providerMessage})"
    };
}
