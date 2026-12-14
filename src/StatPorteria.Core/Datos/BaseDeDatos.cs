using Microsoft.Data.Sqlite;

namespace StatPorteria.Core.Datos;

/// <summary>
/// Archivo SQLite de STAT Portería. Crea y actualiza el esquema al abrir.
/// Cada versión del esquema se aplica una sola vez (PRAGMA user_version).
/// </summary>
public sealed class BaseDeDatos
{
    public const string NombreArchivo = "porteria.db";

    private readonly string _connectionString;

    public BaseDeDatos(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
        }.ToString();

        Migrar();
    }

    public string Path { get; }

    /// <summary>Carpeta de datos por defecto: %LOCALAPPDATA%\STAT Porteria.</summary>
    public static string RutaPorDefecto() =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "STAT Porteria",
            NombreArchivo);

    public SqliteConnection Abrir()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static readonly string[] Migraciones =
    [
        // 1: directorio de destinos y contactos
        """
        CREATE TABLE places (
            id          INTEGER PRIMARY KEY,
            kind        INTEGER NOT NULL CHECK (kind IN (1, 2)),
            label       TEXT    NOT NULL,
            label_key   TEXT    NOT NULL,
            active      INTEGER NOT NULL DEFAULT 1,
            created_at  TEXT    NOT NULL,
            updated_at  TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX ux_places_active ON places(kind, label_key) WHERE active = 1;

        CREATE TABLE contacts (
            id               INTEGER PRIMARY KEY,
            place_id         INTEGER NOT NULL REFERENCES places(id),
            kind             INTEGER NOT NULL CHECK (kind IN (1, 2)),
            full_name        TEXT    NOT NULL,
            name_key         TEXT    NOT NULL,
            phone            TEXT    NOT NULL,
            email            TEXT,
            whatsapp_opt_in  INTEGER NOT NULL DEFAULT 0,
            email_opt_in     INTEGER NOT NULL DEFAULT 0,
            active           INTEGER NOT NULL DEFAULT 1,
            created_at       TEXT    NOT NULL,
            updated_at       TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX ux_contacts_active ON contacts(place_id, kind, name_key) WHERE active = 1;
        CREATE INDEX ix_contacts_place ON contacts(place_id);
        """,

        // 2: visitantes y visitas
        """
        CREATE TABLE visitors (
            id            INTEGER PRIMARY KEY,
            document      TEXT    NOT NULL UNIQUE,
            given_names   TEXT    NOT NULL,
            family_names  TEXT    NOT NULL,
            created_at    TEXT    NOT NULL,
            updated_at    TEXT    NOT NULL
        );

        CREATE TABLE visits (
            id               INTEGER PRIMARY KEY,
            visitor_id       INTEGER REFERENCES visitors(id),
            document         TEXT,
            given_names      TEXT    NOT NULL,
            family_names     TEXT    NOT NULL,
            name_key         TEXT    NOT NULL,
            place_id         INTEGER NOT NULL REFERENCES places(id),
            contact_id       INTEGER REFERENCES contacts(id),
            authorized_by    TEXT    NOT NULL,
            host_authorized  INTEGER NOT NULL DEFAULT 0,
            plate            TEXT,
            photo            TEXT,
            is_test          INTEGER NOT NULL DEFAULT 0,
            entered_at       TEXT    NOT NULL,
            exited_at        TEXT
        );
        CREATE UNIQUE INDEX ux_visits_inside_document ON visits(document) WHERE exited_at IS NULL AND document IS NOT NULL;
        CREATE INDEX ix_visits_inside ON visits(exited_at) WHERE exited_at IS NULL;
        CREATE INDEX ix_visits_entered ON visits(entered_at DESC);
        CREATE INDEX ix_visits_document ON visits(document);
        """,

        // 3: correspondencia y avisos manuales
        """
        CREATE TABLE parcels (
            id            INTEGER PRIMARY KEY,
            place_id      INTEGER NOT NULL REFERENCES places(id),
            contact_id    INTEGER NOT NULL REFERENCES contacts(id),
            addressee     TEXT    NOT NULL,
            sender        TEXT,
            description   TEXT    NOT NULL,
            guide         TEXT,
            search_key    TEXT    NOT NULL,
            is_test       INTEGER NOT NULL DEFAULT 0,
            received_at   TEXT    NOT NULL,
            delivered_at  TEXT,
            delivered_to  TEXT
        );
        CREATE INDEX ix_parcels_pending ON parcels(delivered_at) WHERE delivered_at IS NULL;
        CREATE INDEX ix_parcels_received ON parcels(received_at DESC);

        CREATE TABLE parcel_notices (
            id           INTEGER PRIMARY KEY,
            parcel_id    INTEGER NOT NULL REFERENCES parcels(id) ON DELETE CASCADE,
            contact_id   INTEGER NOT NULL REFERENCES contacts(id),
            channel      TEXT    NOT NULL CHECK (channel IN ('WhatsApp', 'Correo')),
            notified_at  TEXT    NOT NULL
        );
        CREATE INDEX ix_parcel_notices_parcel ON parcel_notices(parcel_id);
        """,
    ];

    public static int VersionEsquema => Migraciones.Length;

    private void Migrar()
    {
        using var connection = Abrir();
        using var get = connection.CreateCommand();
        get.CommandText = "PRAGMA user_version;";
        var actual = Convert.ToInt32(get.ExecuteScalar());

        if (actual > Migraciones.Length)
            throw new InvalidOperationException(
                "Este archivo de datos es de una versión más nueva de STAT Portería. Actualiza la aplicación.");

        for (var i = actual; i < Migraciones.Length; i++)
        {
            using var tx = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = Migraciones[i] + $"\nPRAGMA user_version = {i + 1};";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    internal static string Ahora() => DateTime.UtcNow.ToString("O");
}
