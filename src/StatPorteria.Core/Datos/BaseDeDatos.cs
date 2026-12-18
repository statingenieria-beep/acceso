using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;

namespace StatPorteria.Core.Datos;

/// <summary>
/// Archivo SQLite de STAT Portería. Crea y actualiza el esquema al abrir.
/// Cada versión del esquema se aplica una sola vez (PRAGMA user_version).
/// </summary>
public sealed class BaseDeDatos
{
    public const string NombreArchivo = "porteria.db";

    private readonly string _connectionString;

    public BaseDeDatos(string path, byte[] claveDatos)
    {
        Path = System.IO.Path.GetFullPath(path);
        Cifrador = new Cifrador(claveDatos);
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
        ProtegerDatosPendientes();
    }

    public string Path { get; }

    /// <summary>Cifra cédulas y fotos con la clave de esta instalación.</summary>
    public Cifrador Cifrador { get; }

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

        // 4: cédulas protegidas. La columna document pasa a guardar la huella (HMAC), no el número.
        """
        ALTER TABLE visitors ADD COLUMN doc_mask TEXT;
        ALTER TABLE visitors ADD COLUMN doc_enc TEXT;
        ALTER TABLE visits ADD COLUMN doc_mask TEXT;
        ALTER TABLE visits ADD COLUMN doc_enc TEXT;
        """,

        // 5: usuarios, roles y quién hizo cada registro
        """
        CREATE TABLE users (
            id               INTEGER PRIMARY KEY,
            username         TEXT    NOT NULL COLLATE NOCASE,
            full_name        TEXT    NOT NULL,
            role             INTEGER NOT NULL CHECK (role IN (1, 2)),
            pass_hash        TEXT    NOT NULL,
            must_change      INTEGER NOT NULL DEFAULT 0,
            active           INTEGER NOT NULL DEFAULT 1,
            failed_attempts  INTEGER NOT NULL DEFAULT 0,
            locked_until     TEXT,
            last_login       TEXT,
            created_at       TEXT    NOT NULL,
            updated_at       TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX ux_users_username ON users(username);

        CREATE TABLE audit_log (
            id       INTEGER PRIMARY KEY,
            user_id  INTEGER REFERENCES users(id),
            action   TEXT    NOT NULL,
            detail   TEXT,
            at       TEXT    NOT NULL
        );
        CREATE INDEX ix_audit_at ON audit_log(at DESC);

        ALTER TABLE visits ADD COLUMN created_by INTEGER REFERENCES users(id);
        ALTER TABLE visits ADD COLUMN exited_by INTEGER REFERENCES users(id);
        ALTER TABLE parcels ADD COLUMN received_by INTEGER REFERENCES users(id);
        ALTER TABLE parcels ADD COLUMN delivered_by INTEGER REFERENCES users(id);
        ALTER TABLE parcel_notices ADD COLUMN user_id INTEGER REFERENCES users(id);
        """,

        // 6: sincronización con el servidor. Los disparadores anotan cada cambio; el programa los envía en orden.
        // En usuarios solo cuentan los cambios de la cuenta, no los intentos de ingreso.
        """
        CREATE TABLE sync_changes (
            seq     INTEGER PRIMARY KEY AUTOINCREMENT,
            tbl     TEXT    NOT NULL,
            row_id  INTEGER NOT NULL
        );
        CREATE TABLE sync_settings (
            key    TEXT PRIMARY KEY,
            value  TEXT
        );
        CREATE TRIGGER sync_places_i AFTER INSERT ON places BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('places', NEW.id); END;
        CREATE TRIGGER sync_places_u AFTER UPDATE ON places BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('places', NEW.id); END;
        CREATE TRIGGER sync_places_d AFTER DELETE ON places BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('places', OLD.id); END;
        CREATE TRIGGER sync_contacts_i AFTER INSERT ON contacts BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('contacts', NEW.id); END;
        CREATE TRIGGER sync_contacts_u AFTER UPDATE ON contacts BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('contacts', NEW.id); END;
        CREATE TRIGGER sync_contacts_d AFTER DELETE ON contacts BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('contacts', OLD.id); END;
        CREATE TRIGGER sync_visits_i AFTER INSERT ON visits BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('visits', NEW.id); END;
        CREATE TRIGGER sync_visits_u AFTER UPDATE ON visits BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('visits', NEW.id); END;
        CREATE TRIGGER sync_visits_d AFTER DELETE ON visits BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('visits', OLD.id); END;
        CREATE TRIGGER sync_parcels_i AFTER INSERT ON parcels BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('parcels', NEW.id); END;
        CREATE TRIGGER sync_parcels_u AFTER UPDATE ON parcels BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('parcels', NEW.id); END;
        CREATE TRIGGER sync_parcels_d AFTER DELETE ON parcels BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('parcels', OLD.id); END;
        CREATE TRIGGER sync_parcel_notices_i AFTER INSERT ON parcel_notices BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('parcel_notices', NEW.id); END;
        CREATE TRIGGER sync_parcel_notices_u AFTER UPDATE ON parcel_notices BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('parcel_notices', NEW.id); END;
        CREATE TRIGGER sync_parcel_notices_d AFTER DELETE ON parcel_notices BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('parcel_notices', OLD.id); END;
        CREATE TRIGGER sync_users_i AFTER INSERT ON users BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('users', NEW.id); END;
        CREATE TRIGGER sync_users_u AFTER UPDATE OF username, full_name, role, pass_hash, must_change, active ON users BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('users', NEW.id); END;
        CREATE TRIGGER sync_users_d AFTER DELETE ON users BEGIN INSERT INTO sync_changes(tbl, row_id) VALUES ('users', OLD.id); END;
        """,

        // 7: cambios hechos desde el panel web que el servidor envía a este PC (p. ej. el directorio).
        // Se anota cada uno al aplicarlo para no repetirlo y para informar el resultado al servidor.
        """
        CREATE TABLE sync_applied (
            cmd_id    INTEGER PRIMARY KEY,
            error     TEXT,
            reported  INTEGER NOT NULL DEFAULT 0,
            at        TEXT    NOT NULL
        );
        """,

        // 8: estado de la licencia que no se borra al desvincular el PC (inicio de la prueba, reloj más alto visto).
        "CREATE TABLE license_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);",

        // 9: Ley 1581: cada ingreso guarda que el visitante conoció el aviso de privacidad y autorizó el uso de sus datos.
        "ALTER TABLE visits ADD COLUMN data_consent INTEGER NOT NULL DEFAULT 0;",

        // 10: datos compartidos del edificio. Cada registro tiene un identificador único (uid) que es el mismo en el
        // PC, en el servidor y en los celulares; rep_log anota cada cambio por uid para subir y bajar en orden.
        // Las visitas guardan por qué portería entraron y salieron.
        """
        CREATE TABLE rep_log (
            seq  INTEGER PRIMARY KEY AUTOINCREMENT,
            tbl  TEXT NOT NULL,
            uid  TEXT NOT NULL,
            src  TEXT
        );
        CREATE INDEX ix_rep_log_uid ON rep_log(tbl, uid);
        ALTER TABLE visits ADD COLUMN entry_gate TEXT;
        ALTER TABLE visits ADD COLUMN exit_gate TEXT;
        ALTER TABLE users ADD COLUMN uid TEXT;
        UPDATE users SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_users_uid ON users(uid);
        CREATE TRIGGER uid_users AFTER INSERT ON users WHEN NEW.uid IS NULL BEGIN UPDATE users SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_users_i AFTER INSERT ON users WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('users', NEW.uid); END;
        CREATE TRIGGER rep_users_u AFTER UPDATE OF uid, username, full_name, role, pass_hash, must_change, active ON users WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('users', NEW.uid); END;
        CREATE TRIGGER rep_users_d AFTER DELETE ON users WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('users', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'users', uid FROM users ORDER BY id;
        ALTER TABLE places ADD COLUMN uid TEXT;
        UPDATE places SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_places_uid ON places(uid);
        CREATE TRIGGER uid_places AFTER INSERT ON places WHEN NEW.uid IS NULL BEGIN UPDATE places SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_places_i AFTER INSERT ON places WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('places', NEW.uid); END;
        CREATE TRIGGER rep_places_u AFTER UPDATE ON places WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('places', NEW.uid); END;
        CREATE TRIGGER rep_places_d AFTER DELETE ON places WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('places', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'places', uid FROM places ORDER BY id;
        ALTER TABLE contacts ADD COLUMN uid TEXT;
        UPDATE contacts SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_contacts_uid ON contacts(uid);
        CREATE TRIGGER uid_contacts AFTER INSERT ON contacts WHEN NEW.uid IS NULL BEGIN UPDATE contacts SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_contacts_i AFTER INSERT ON contacts WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('contacts', NEW.uid); END;
        CREATE TRIGGER rep_contacts_u AFTER UPDATE ON contacts WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('contacts', NEW.uid); END;
        CREATE TRIGGER rep_contacts_d AFTER DELETE ON contacts WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('contacts', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'contacts', uid FROM contacts ORDER BY id;
        ALTER TABLE visitors ADD COLUMN uid TEXT;
        UPDATE visitors SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_visitors_uid ON visitors(uid);
        CREATE TRIGGER uid_visitors AFTER INSERT ON visitors WHEN NEW.uid IS NULL BEGIN UPDATE visitors SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_visitors_i AFTER INSERT ON visitors WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('visitors', NEW.uid); END;
        CREATE TRIGGER rep_visitors_u AFTER UPDATE ON visitors WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('visitors', NEW.uid); END;
        CREATE TRIGGER rep_visitors_d AFTER DELETE ON visitors WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('visitors', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'visitors', uid FROM visitors ORDER BY id;
        ALTER TABLE visits ADD COLUMN uid TEXT;
        UPDATE visits SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_visits_uid ON visits(uid);
        CREATE TRIGGER uid_visits AFTER INSERT ON visits WHEN NEW.uid IS NULL BEGIN UPDATE visits SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_visits_i AFTER INSERT ON visits WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('visits', NEW.uid); END;
        CREATE TRIGGER rep_visits_u AFTER UPDATE ON visits WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('visits', NEW.uid); END;
        CREATE TRIGGER rep_visits_d AFTER DELETE ON visits WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('visits', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'visits', uid FROM visits ORDER BY id;
        ALTER TABLE parcels ADD COLUMN uid TEXT;
        UPDATE parcels SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_parcels_uid ON parcels(uid);
        CREATE TRIGGER uid_parcels AFTER INSERT ON parcels WHEN NEW.uid IS NULL BEGIN UPDATE parcels SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_parcels_i AFTER INSERT ON parcels WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('parcels', NEW.uid); END;
        CREATE TRIGGER rep_parcels_u AFTER UPDATE ON parcels WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('parcels', NEW.uid); END;
        CREATE TRIGGER rep_parcels_d AFTER DELETE ON parcels WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('parcels', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'parcels', uid FROM parcels ORDER BY id;
        ALTER TABLE parcel_notices ADD COLUMN uid TEXT;
        UPDATE parcel_notices SET uid = lower(hex(randomblob(16)));
        CREATE UNIQUE INDEX ux_parcel_notices_uid ON parcel_notices(uid);
        CREATE TRIGGER uid_parcel_notices AFTER INSERT ON parcel_notices WHEN NEW.uid IS NULL BEGIN UPDATE parcel_notices SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_parcel_notices_i AFTER INSERT ON parcel_notices WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('parcel_notices', NEW.uid); END;
        CREATE TRIGGER rep_parcel_notices_u AFTER UPDATE ON parcel_notices WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('parcel_notices', NEW.uid); END;
        CREATE TRIGGER rep_parcel_notices_d AFTER DELETE ON parcel_notices WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('parcel_notices', OLD.uid); END;
        INSERT INTO rep_log(tbl, uid) SELECT 'parcel_notices', uid FROM parcel_notices ORDER BY id;
        """,

        // 11: usuarios eliminados que tienen historial (registraron visitas o paquetes): no se borran para no perder
        // quién hizo cada registro, pero quedan desactivados y fuera de la lista.
        """
        ALTER TABLE users ADD COLUMN deleted INTEGER NOT NULL DEFAULT 0;
        DROP TRIGGER rep_users_u;
        CREATE TRIGGER rep_users_u AFTER UPDATE OF uid, username, full_name, role, pass_hash, must_change, active, deleted ON users WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('users', NEW.uid); END;
        """,

        // 12: métricas mensuales (paquetes entregados por mes) sin recorrer toda la tabla.
        "CREATE INDEX ix_parcels_delivered ON parcels(delivered_at) WHERE delivered_at IS NOT NULL;",

        // 13: pases de visitantes preautorizados por un residente (código de 6 dígitos) y lista de personas o vehículos
        // no autorizados (todo el edificio o solo un apartamento), con el registro de cada intento de ingreso.
        """
        CREATE TABLE preauths (
            id             INTEGER PRIMARY KEY,
            uid            TEXT,
            code           TEXT NOT NULL,
            place_id       INTEGER NOT NULL REFERENCES places(id),
            contact_id     INTEGER REFERENCES contacts(id),
            document       TEXT,
            doc_mask       TEXT,
            doc_enc        TEXT,
            given_names    TEXT NOT NULL,
            family_names   TEXT NOT NULL DEFAULT '',
            plate          TEXT,
            valid_from     TEXT NOT NULL,
            valid_to       TEXT NOT NULL,
            multi          INTEGER NOT NULL DEFAULT 0,
            uses           INTEGER NOT NULL DEFAULT 0,
            last_used_at   TEXT,
            cancelled      INTEGER NOT NULL DEFAULT 0,
            authorized_by  TEXT NOT NULL,
            created_at     TEXT NOT NULL,
            updated_at     TEXT NOT NULL
        );
        CREATE INDEX ix_preauths_code ON preauths(code);
        CREATE INDEX ix_preauths_place ON preauths(place_id, valid_to);
        CREATE UNIQUE INDEX ux_preauths_uid ON preauths(uid);
        CREATE TRIGGER uid_preauths AFTER INSERT ON preauths WHEN NEW.uid IS NULL BEGIN UPDATE preauths SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_preauths_i AFTER INSERT ON preauths WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('preauths', NEW.uid); END;
        CREATE TRIGGER rep_preauths_u AFTER UPDATE ON preauths WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('preauths', NEW.uid); END;
        CREATE TRIGGER rep_preauths_d AFTER DELETE ON preauths WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('preauths', OLD.uid); END;
        CREATE TABLE blocked (
            id          INTEGER PRIMARY KEY,
            uid         TEXT,
            kind        INTEGER NOT NULL,          -- 1 cédula, 2 placa
            value_key   TEXT NOT NULL,             -- huella de la cédula o placa normalizada
            value_mask  TEXT NOT NULL,
            doc_enc     TEXT,
            full_name   TEXT,
            reason      TEXT NOT NULL,
            place_id    INTEGER REFERENCES places(id),  -- NULL = todo el edificio
            added_by    TEXT NOT NULL,
            active      INTEGER NOT NULL DEFAULT 1,
            created_at  TEXT NOT NULL,
            updated_at  TEXT NOT NULL
        );
        CREATE INDEX ix_blocked_key ON blocked(value_key) WHERE active = 1;
        CREATE UNIQUE INDEX ux_blocked_uid ON blocked(uid);
        CREATE TRIGGER uid_blocked AFTER INSERT ON blocked WHEN NEW.uid IS NULL BEGIN UPDATE blocked SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_blocked_i AFTER INSERT ON blocked WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('blocked', NEW.uid); END;
        CREATE TRIGGER rep_blocked_u AFTER UPDATE ON blocked WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('blocked', NEW.uid); END;
        CREATE TRIGGER rep_blocked_d AFTER DELETE ON blocked WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('blocked', OLD.uid); END;
        CREATE TABLE blocked_hits (
            id          INTEGER PRIMARY KEY,
            uid         TEXT,
            blocked_id  INTEGER NOT NULL REFERENCES blocked(id),
            at          TEXT NOT NULL,
            user_id     INTEGER REFERENCES users(id),
            gate        TEXT
        );
        CREATE INDEX ix_blocked_hits_at ON blocked_hits(at);
        CREATE UNIQUE INDEX ux_blocked_hits_uid ON blocked_hits(uid);
        CREATE TRIGGER uid_blocked_hits AFTER INSERT ON blocked_hits WHEN NEW.uid IS NULL BEGIN UPDATE blocked_hits SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id; END;
        CREATE TRIGGER rep_blocked_hits_i AFTER INSERT ON blocked_hits WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('blocked_hits', NEW.uid); END;
        CREATE TRIGGER rep_blocked_hits_u AFTER UPDATE ON blocked_hits WHEN NEW.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('blocked_hits', NEW.uid); END;
        CREATE TRIGGER rep_blocked_hits_d AFTER DELETE ON blocked_hits WHEN OLD.uid IS NOT NULL BEGIN INSERT INTO rep_log(tbl, uid) VALUES ('blocked_hits', OLD.uid); END;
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

    /// <summary>
    /// Convierte datos guardados en claro por versiones anteriores: cédulas a huella + cifrado,
    /// y fotos .jpg a archivos cifrados .stf. Es idempotente.
    /// </summary>
    private void ProtegerDatosPendientes()
    {
        using var c = Abrir();
        using var tx = c.BeginTransaction();
        foreach (var tabla in new[] { "visitors", "visits" })
        {
            var pendientes = new List<(long Id, string Doc)>();
            using (var cmd = Sql.Command(c, tx, $"SELECT id, document FROM {tabla} WHERE document IS NOT NULL AND doc_mask IS NULL"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) pendientes.Add((r.GetInt64(0), r.GetString(1)));

            foreach (var (id, doc) in pendientes)
            {
                Sql.Exec(c, tx, $"UPDATE {tabla} SET document = $h, doc_mask = $m, doc_enc = $e WHERE id = $id",
                    ("$h", Cifrador.Huella(doc)), ("$m", Visitas.ReglasVisita.Enmascarar(doc)),
                    ("$e", Cifrador.CifrarTexto(doc)), ("$id", id));
            }
        }

        var carpeta = System.IO.Path.GetDirectoryName(Path)!;
        var fotos = new List<(long Id, string Rel)>();
        using (var cmd = Sql.Command(c, tx, "SELECT id, photo FROM visits WHERE photo LIKE '%.jpg'"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) fotos.Add((r.GetInt64(0), r.GetString(1)));

        var borrar = new List<string>();
        foreach (var (id, rel) in fotos)
        {
            var origen = System.IO.Path.Combine(carpeta, rel);
            if (!File.Exists(origen)) continue;
            var nuevo = System.IO.Path.ChangeExtension(rel, Visitas.FotoStore.ExtensionCifrada);
            File.WriteAllBytes(System.IO.Path.Combine(carpeta, nuevo), Cifrador.Cifrar(File.ReadAllBytes(origen)));
            Sql.Exec(c, tx, "UPDATE visits SET photo = $p WHERE id = $id", ("$p", nuevo.Replace('\\', '/')), ("$id", id));
            borrar.Add(origen);
        }
        tx.Commit();
        foreach (var f in borrar)
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    internal static string Ahora() => DateTime.UtcNow.ToString("O");
}
