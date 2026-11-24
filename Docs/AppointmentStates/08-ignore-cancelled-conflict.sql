-- =============================================================================
-- Paso 8: check_diary_conflict ignora las citas CANCELADAS
-- Branch de base de datos: develop (confirmamed_db_dev)
-- =============================================================================
-- Problema:
--   Al crear la agenda de un doctor (create_diary) el validador llama a
--   check_diary_conflict para evitar solapes. Pero cancel_appointment deja la
--   cita cancelada con is_occuped = true a propósito (ver 03-cancel-noshow.sql),
--   para que ese turno no se vuelva a ofrecer en el flujo de reserva.
--   Como consecuencia, una cita 'cancelada' seguía bloqueando la creación de una
--   nueva agenda del doctor en ese mismo horario.
--
-- Arreglo:
--   La detección de conflicto debe ignorar las citas en estado 'cancelada'.
--   El turno cancelado sigue existiendo (y sigue sin reofrecerse en reserva),
--   pero ya no impide que el doctor tenga una nueva agenda en ese horario.
--
-- Nota: 'no_asistio' y 'finalizada' corresponden a citas que ya ocurrieron
--   (fecha/hora en el pasado), así que no afectan la creación de agendas futuras;
--   si en el futuro quieres permitir recrear sobre ellas, se agregan al NOT IN.
-- =============================================================================

BEGIN;

CREATE OR REPLACE FUNCTION public.check_diary_conflict(
    p_dates      date[],
    p_start_hour time,
    p_end_hour   time,
    p_doctor_id  integer
)
RETURNS boolean
LANGUAGE sql
STABLE
AS $$
    SELECT EXISTS (
        SELECT 1
        FROM appointments a
        WHERE a.doctor_id        = p_doctor_id
          AND a.date_appointment = ANY (p_dates)
          -- Solape de rangos horarios: [start, end) se cruza con [p_start, p_end)
          AND a.start_hour < p_end_hour
          AND a.end_hour   > p_start_hour
          -- >>> Ignorar las citas canceladas <<<
          AND a.state_id <> (SELECT id FROM appointment_states WHERE code = 'cancelada')
    );
$$;

COMMIT;
