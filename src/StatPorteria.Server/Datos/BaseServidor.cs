using Npgsql;

namespace StatPorteria.Server.Datos;

/// <summary>Conexión a PostgreSQL y migraciones del esquema (tabla esquema_version).</summary>
public sealed class BaseServidor(NpgsqlDataSource fuente)
{
    public NpgsqlDataSource Fuente { get; } = fuente;

    public async Task<NpgsqlConnection> AbrirAsync(CancellationToken ct = default) =>
        await Fuente.OpenConnectionAsync(ct);

    // Cada migración se aplica una sola vez y en orden. Nunca se edita una ya publicada: se agrega otra.
    private static readonly string[] Migraciones =
    [
        """
        CREATE TABLE edificios (
            id          uuid PRIMARY KEY,
            nombre      text NOT NULL,
            nit         text,
            contacto    text,
            activo      boolean NOT NULL DEFAULT true,
            creado      timestamptz NOT NULL DEFAULT now(),
            actualizado timestamptz NOT NULL DEFAULT now()
        );
        CREATE UNIQUE INDEX ux_edificios_nombre ON edificios (lower(nombre)) WHERE activo;

        CREATE TABLE operadores (
            id              bigserial PRIMARY KEY,
            usuario         text NOT NULL UNIQUE,
            nombre          text NOT NULL,
            pass_hash       text NOT NULL,
            activo          boolean NOT NULL DEFAULT true,
            intentos        int NOT NULL DEFAULT 0,
            bloqueado_hasta timestamptz,
            ultimo_ingreso  timestamptz,
            creado          timestamptz NOT NULL DEFAULT now()
        );

        CREATE TABLE sesiones (
            token_hash  bytea PRIMARY KEY,
            operador_id bigint NOT NULL REFERENCES operadores(id),
            creada      timestamptz NOT NULL DEFAULT now(),
            expira      timestamptz NOT NULL
        );
        CREATE INDEX ix_sesiones_expira ON sesiones (expira);

        CREATE TABLE licencias (
            id              uuid PRIMARY KEY,
            edificio_id     uuid NOT NULL REFERENCES edificios(id),
            puestos         int NOT NULL CHECK (puestos BETWEEN 1 AND 50),
            vence           date NOT NULL,
            estado          text NOT NULL CHECK (estado IN ('activa', 'suspendida')),
            codigo_hash     bytea NOT NULL UNIQUE,
            nota            text,
            creada          timestamptz NOT NULL DEFAULT now(),
            actualizada     timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX ix_licencias_edificio ON licencias (edificio_id);

        CREATE TABLE puestos (
            id              uuid PRIMARY KEY,
            licencia_id     uuid NOT NULL REFERENCES licencias(id),
            nombre          text NOT NULL,
            token_hash      bytea NOT NULL UNIQUE,
            activo          boolean NOT NULL DEFAULT true,
            activado        timestamptz NOT NULL DEFAULT now(),
            ultimo_contacto timestamptz
        );
        CREATE INDEX ix_puestos_licencia ON puestos (licencia_id);

        CREATE TABLE auditoria (
            id          bigserial PRIMARY KEY,
            operador_id bigint REFERENCES operadores(id),
            edificio_id uuid REFERENCES edificios(id),
            accion      text NOT NULL,
            detalle     text,
            en          timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX ix_auditoria_en ON auditoria (en DESC);

        -- Clave privada con que el servidor firma las licencias (cifrada con STAT_CLAVE_MAESTRA).
        CREATE TABLE claves (
            nombre  text PRIMARY KEY,
            valor   bytea NOT NULL,
            creada  timestamptz NOT NULL DEFAULT now()
        );
        """,

        // 2: copia de los datos de cada portería (directorio, visitas, correspondencia, usuarios).
        // Cada PC tiene sus propios números de registro, por eso la llave incluye el puesto.
        """
        CREATE TABLE datos_edificio (
            edificio_id uuid   NOT NULL REFERENCES edificios(id),
            puesto_id   uuid   NOT NULL REFERENCES puestos(id),
            tabla       text   NOT NULL,
            local_id    bigint NOT NULL,
            datos       jsonb,
            borrado     boolean NOT NULL DEFAULT false,
            actualizado timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (edificio_id, puesto_id, tabla, local_id)
        );
        CREATE INDEX ix_datos_edificio_tabla ON datos_edificio (edificio_id, tabla) WHERE NOT borrado;
        ALTER TABLE puestos ADD COLUMN ultima_sync timestamptz;
        """,

        // 3: panel web del administrador de cada edificio (entra con su usuario del programa de portería).
        """
        CREATE TABLE sesiones_edificio (
            token_hash    bytea PRIMARY KEY,
            edificio_id   uuid   NOT NULL REFERENCES edificios(id),
            puesto_id     uuid   NOT NULL REFERENCES puestos(id),
            usuario_local bigint NOT NULL,
            creada        timestamptz NOT NULL DEFAULT now(),
            expira        timestamptz NOT NULL
        );
        CREATE INDEX ix_sesiones_edificio_expira ON sesiones_edificio (expira);

        CREATE TABLE intentos_web (
            clave           text PRIMARY KEY,
            intentos        int NOT NULL DEFAULT 0,
            bloqueado_hasta timestamptz
        );
        """,

        // 4: cambios hechos en el panel web del edificio que el PC de portería debe aplicar (p. ej. el directorio).
        """
        CREATE TABLE comandos_puesto (
            id            bigserial PRIMARY KEY,
            puesto_id     uuid   NOT NULL REFERENCES puestos(id),
            tipo          text   NOT NULL,
            datos         jsonb  NOT NULL,
            usuario_local bigint NOT NULL,
            usuario       text   NOT NULL,
            creado        timestamptz NOT NULL DEFAULT now(),
            aplicado      timestamptz,
            error         text
        );
        CREATE INDEX ix_comandos_pendientes ON comandos_puesto (puesto_id, id) WHERE aplicado IS NULL;
        """,

        // 5: versión del programa de portería de cada puesto (los anteriores a 1.2.0 no la envían).
        "ALTER TABLE puestos ADD COLUMN programa_version text;",

        // 6: un administrador que maneja varios edificios (o varias porterías) entra una vez y elige cuál ver.
        """
        CREATE TABLE sesiones_edificio_accesos (
            token_hash    bytea  NOT NULL REFERENCES sesiones_edificio(token_hash) ON DELETE CASCADE,
            edificio_id   uuid   NOT NULL REFERENCES edificios(id),
            puesto_id     uuid   NOT NULL REFERENCES puestos(id),
            usuario_local bigint NOT NULL,
            PRIMARY KEY (token_hash, puesto_id)
        );
        """,

        // 7: cuentas de clientes que se registran solos en la web. STAT aprueba cada cuenta una vez; después sus
        // edificios reciben una licencia de prueba automática. El nombre del edificio es único por cuenta.
        """
        CREATE TABLE cuentas (
            id              uuid PRIMARY KEY,
            correo          text NOT NULL,
            nombre          text NOT NULL,
            telefono        text,
            empresa         text,
            pass_hash       text NOT NULL,
            estado          text NOT NULL DEFAULT 'pendiente' CHECK (estado IN ('pendiente', 'aprobada', 'rechazada')),
            intentos        int  NOT NULL DEFAULT 0,
            bloqueado_hasta timestamptz,
            creada          timestamptz NOT NULL DEFAULT now(),
            revisada        timestamptz
        );
        CREATE UNIQUE INDEX ux_cuentas_correo ON cuentas (lower(correo));
        CREATE TABLE sesiones_cuenta (
            token_hash bytea PRIMARY KEY,
            cuenta_id  uuid NOT NULL REFERENCES cuentas(id) ON DELETE CASCADE,
            expira     timestamptz NOT NULL
        );
        ALTER TABLE edificios ADD COLUMN cuenta_id uuid REFERENCES cuentas(id);
        DROP INDEX ux_edificios_nombre;
        CREATE UNIQUE INDEX ux_edificios_nombre ON edificios (coalesce(cuenta_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(nombre)) WHERE activo;
        """,

        // 8: STAT puede dar una contraseña temporal a una cuenta; el cliente la cambia al entrar.
        "ALTER TABLE cuentas ADD COLUMN debe_cambiar boolean NOT NULL DEFAULT false;",

        // 9: el dueño de la cuenta abre el panel de sus edificios sin el usuario del programa.
        "ALTER TABLE sesiones_edificio ADD COLUMN cuenta_id uuid REFERENCES cuentas(id) ON DELETE CASCADE;",

        // 10: porterías sin PC. El servidor guarda la portería (porterias_nube, que sincroniza como un puesto "nube" que no
        // cuenta en la licencia) y cada celular activado es un puesto "celular" que sí cuenta.
        """
        ALTER TABLE puestos ADD COLUMN tipo text NOT NULL DEFAULT 'pc' CHECK (tipo IN ('pc', 'celular', 'nube'));
        CREATE TABLE porterias_nube (
            id          uuid PRIMARY KEY,
            licencia_id uuid NOT NULL UNIQUE REFERENCES licencias(id),
            puesto_id   uuid REFERENCES puestos(id),
            clave       bytea NOT NULL,
            creada      timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE sesiones_movil (
            token_hash    bytea PRIMARY KEY,
            puesto_id     uuid NOT NULL REFERENCES puestos(id),
            usuario_local bigint NOT NULL,
            expira        timestamptz NOT NULL
        );
        """,

        // 11: los códigos de activación se guardan también cifrados (el dueño los ve con su contraseña) y la prueba
        // gratis queda registrada por correo, aunque la cuenta se elimine y se registre de nuevo.
        """
        ALTER TABLE licencias ADD COLUMN codigo_cifrado bytea;
        CREATE TABLE pruebas_usadas (
            correo text PRIMARY KEY,
            usada  timestamptz NOT NULL DEFAULT now()
        );
        INSERT INTO pruebas_usadas(correo)
            SELECT DISTINCT lower(a.correo) FROM cuentas a WHERE EXISTS (SELECT 1 FROM edificios e WHERE e.cuenta_id = a.id)
        ON CONFLICT DO NOTHING;
        """,

        // 12: enlace personal de cada residente para preautorizar visitas (sin usuario ni contraseña). Un enlace nuevo
        // reemplaza al anterior de esa persona.
        """
        CREATE TABLE enlaces_residente (
            id           uuid PRIMARY KEY,
            token_hash   bytea NOT NULL UNIQUE,
            porteria_id  uuid NOT NULL REFERENCES porterias_nube(id) ON DELETE CASCADE,
            contacto_uid text NOT NULL,
            creado       timestamptz NOT NULL DEFAULT now(),
            ultimo_uso   timestamptz,
            activo       boolean NOT NULL DEFAULT true
        );
        CREATE INDEX ix_enlaces_residente_contacto ON enlaces_residente(porteria_id, contacto_uid);
        """,
        // 13: el enlace del residente se guarda cifrado para reenviarlo igual (la portería no lo cambia al reenviarlo).
        """
        ALTER TABLE enlaces_residente ADD COLUMN token_cifrado bytea;
        """,

        // 14: velocidad con muchos edificios (cada PC sincroniza cada 15 s y busca por puesto; el inicio de sesión web busca
        // por usuario) y sesiones web atadas a la contraseña con la que se abrieron: al cambiarla, dejan de servir.
        """
        CREATE INDEX ix_datos_edificio_puesto ON datos_edificio (puesto_id, tabla, local_id);
        CREATE INDEX ix_datos_edificio_usuario ON datos_edificio (lower(datos->>'username')) WHERE tabla = 'users' AND NOT borrado;
        ALTER TABLE sesiones_edificio ADD COLUMN clave_huella bytea;
        ALTER TABLE sesiones_edificio_accesos ADD COLUMN clave_huella bytea;
        """,
    ];

    public async Task MigrarAsync(CancellationToken ct = default)
    {
        await using var c = await AbrirAsync(ct);
        await using (var cmd = new NpgsqlCommand(
            "CREATE TABLE IF NOT EXISTS esquema_version (version int PRIMARY KEY, aplicada timestamptz NOT NULL DEFAULT now())", c))
            await cmd.ExecuteNonQueryAsync(ct);

        for (var i = 0; i < Migraciones.Length; i++)
        {
            var version = i + 1;
            await using var tx = await c.BeginTransactionAsync(ct);
            // Bloqueo para que dos instancias no migren a la vez.
            await using (var lk = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7701)", c, tx))
                await lk.ExecuteNonQueryAsync(ct);
            await using (var q = new NpgsqlCommand("SELECT 1 FROM esquema_version WHERE version = $1", c, tx))
            {
                q.Parameters.AddWithValue(version);
                if (await q.ExecuteScalarAsync(ct) is not null)
                {
                    await tx.CommitAsync(ct);
                    continue;
                }
            }
            await using (var m = new NpgsqlCommand(Migraciones[i], c, tx))
                await m.ExecuteNonQueryAsync(ct);
            await using (var v = new NpgsqlCommand("INSERT INTO esquema_version(version) VALUES ($1)", c, tx))
            {
                v.Parameters.AddWithValue(version);
                await v.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
    }

    /// <summary>Espera a que PostgreSQL acepte conexiones (en Docker puede tardar unos segundos al arrancar).</summary>
    public async Task EsperarAsync(TimeSpan maximo, CancellationToken ct = default)
    {
        var limite = DateTime.UtcNow + maximo;
        while (true)
        {
            try
            {
                await using var c = await AbrirAsync(ct);
                return;
            }
            catch (NpgsqlException) when (DateTime.UtcNow < limite)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    public sealed record EntradaAuditoria(DateTime En, string? Operador, string? Edificio, string Accion, string? Detalle);

    public async Task<IReadOnlyList<EntradaAuditoria>> AuditoriaAsync(int limite, CancellationToken ct = default)
    {
        await using var c = await AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT a.en, o.usuario, e.nombre, a.accion, a.detalle
            FROM auditoria a LEFT JOIN operadores o ON o.id = a.operador_id LEFT JOIN edificios e ON e.id = a.edificio_id
            ORDER BY a.id DESC LIMIT $1
            """, c);
        q.Parameters.AddWithValue(Math.Clamp(limite, 1, 1000));
        await using var r = await q.ExecuteReaderAsync(ct);
        var list = new List<EntradaAuditoria>();
        while (await r.ReadAsync(ct))
            list.Add(new EntradaAuditoria(r.GetDateTime(0), r.IsDBNull(1) ? null : r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    public async Task AuditarAsync(NpgsqlConnection c, NpgsqlTransaction? tx, long? operadorId, Guid? edificioId,
        string accion, string? detalle, CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO auditoria(operador_id, edificio_id, accion, detalle) VALUES ($1, $2, $3, $4)", c, tx);
        cmd.Parameters.AddWithValue((object?)operadorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)edificioId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(accion);
        cmd.Parameters.AddWithValue((object?)detalle ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
