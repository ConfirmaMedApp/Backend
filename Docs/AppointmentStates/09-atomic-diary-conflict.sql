-- =============================================================================
-- Paso 9: create_diary valida solapes de forma ATÓMICA (fix condición de carrera)
-- Branch de base de datos: develop (confirmamed_db_dev)
-- =============================================================================
-- Problema (TOCTOU / condición de carrera):
--   Hasta ahora la verificación de "espacio ocupado" se hacía SOLO en el
--   validador de la API (SeveralAppointmentsRequestCreateDtoValidator ->
--   check_diary_conflict) como una consulta aparte, ANTES de llamar a
--   create_diary. Entre esa verificación y el INSERT no había transacción
--   común, bloqueo ni restricción, así que dos solicitudes concurrentes para
--   el mismo doctor/fecha/hora podían pasar ambas la verificación (ninguna veía
--   las filas de la otra) y crear agendas solapadas. La única barrera era el
--   rate limiting, que no garantiza exclusión.
--
-- Arreglo:
--   Mover la verificación DENTRO de create_diary, en la misma transacción que
--   el INSERT, y serializar la creación de agendas del MISMO doctor con un
--   advisory lock transaccional. Así el "verificar y luego insertar" es atómico:
--   una segunda solicitud concurrente queda a la espera del lock y, al continuar,
--   su verificación ya ve las filas recién insertadas por la primera -> detecta
--   el conflicto y no inserta nada.
--
-- Contrato de retorno:
--   >= 0  -> número de turnos (slots) creados.
--   -1    -> NO se creó nada porque el horario ya estaba ocupado (solape).
--            El servicio traduce -1 a 409 Conflict.
--   El validador de la API se conserva como verificación rápida (mensaje
--   amigable 400 en el caso común, sin carrera); esta función es ahora la
--   garantía real de no-solape.
--
-- Nota sobre 'cancelada':
--   Esta función reutiliza check_diary_conflict tal cual está en la base. En
--   develop esa función NO excluye las citas 'cancelada' (el Paso 8 del repo
--   no está aplicado aquí). Si se quiere que las citas canceladas dejen de
--   bloquear, aplicar también 08-ignore-cancelled-conflict.sql. Este paso no
--   cambia esa lógica a propósito, para no alterar el comportamiento vigente.
-- =============================================================================

BEGIN;

CREATE OR REPLACE FUNCTION public.create_diary(
    p_dates        date[],
    p_start_hour   time without time zone,
    p_end_hour     time without time zone,
    p_duration_id  integer,
    p_doctor_id    integer,
    p_speciality_id integer,
    p_user_id      integer DEFAULT NULL::integer
)
RETURNS integer
LANGUAGE plpgsql
AS $function$
declare
    v_date     date;
    v_interval interval;
    v_rows     int;
    v_total    int := 0;
begin
    -- Serializa la creación de agendas del MISMO doctor dentro de la transacción.
    -- Dos llamadas concurrentes al mismo doctor se ejecutan una después de otra;
    -- el lock se libera automáticamente al terminar la transacción.
    perform pg_advisory_xact_lock(hashtext('create_diary'), p_doctor_id);

    -- Verificación de solape en la MISMA transacción y con el lock tomado.
    -- Si ya hay un turno que se cruza, no se inserta nada y se devuelve -1.
    if check_diary_conflict(p_dates, p_start_hour, p_end_hour, p_doctor_id) then
        return -1;
    end if;

    -- obtener el intervalo real desde durations
    select d.interval
    into v_interval
    from durations d
    where d.id = p_duration_id;

    -- recorrer fechas
    foreach v_date in array p_dates loop

        insert into appointments (
            date_appointment,
            start_hour,
            end_hour,
            duration_id,
            doctor_id,
            speciality_id,
            user_id
        )
        select
            v_date,
            slot_start::time,
            (slot_start + v_interval)::time,
            p_duration_id,
            p_doctor_id,
            p_speciality_id,
            p_user_id
        from generate_series(
            v_date + p_start_hour,
            v_date + p_end_hour - v_interval,
            v_interval
        ) as slot_start;

        get diagnostics v_rows = row_count;
        v_total := v_total + v_rows;

    end loop;

    return v_total;
end;
$function$;

COMMIT;
