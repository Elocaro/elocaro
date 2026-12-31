using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <summary>
/// No room is let twice at the same time, also as a further room of a lease (<c>lease_rooms</c>). The term is on the lease and the room on another
/// table, so an exclusion constraint cannot express it: deferred triggers check on commit and report the same error code (23P01).
/// The lock per room makes the second of two simultaneous transactions wait until it sees the first. Existing data is not checked, and
/// shortening a term is always possible.
/// </summary>
public partial class LeaseRoomOverlapProtection : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION check_lease_rooms_free() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE
                checked_lease uuid := CASE WHEN TG_TABLE_NAME = 'leases' THEN NEW.id ELSE (to_jsonb(NEW) ->> 'lease_id')::uuid END;
                room uuid;
            BEGIN
                FOR room IN
                    SELECT l.room_id FROM leases l WHERE l.id = checked_lease AND NOT l.deleted AND l.room_id IS NOT NULL
                    UNION
                    SELECT r.room_id FROM lease_rooms r JOIN leases l ON l.id = r.lease_id WHERE l.id = checked_lease AND NOT l.deleted AND NOT r.deleted
                    ORDER BY 1
                LOOP
                    PERFORM pg_advisory_xact_lock(hashtextextended(room::text, 0));
                    IF EXISTS (
                        SELECT 1 FROM leases mine JOIN leases other ON other.id <> mine.id AND NOT other.deleted
                            AND daterange(other.term_from, other.term_to, '[]') && daterange(mine.term_from, mine.term_to, '[]')
                        WHERE mine.id = checked_lease
                            AND (other.room_id = room OR EXISTS (SELECT 1 FROM lease_rooms r WHERE r.lease_id = other.id AND r.room_id = room AND NOT r.deleted)))
                    THEN
                        RAISE EXCEPTION 'room % is already let in the term of lease %', room, checked_lease USING ERRCODE = 'exclusion_violation';
                    END IF;
                END LOOP;
                RETURN NULL;
            END $$;

            CREATE CONSTRAINT TRIGGER leases_rooms_free_insert AFTER INSERT ON leases DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NOT NEW.deleted) EXECUTE FUNCTION check_lease_rooms_free();

            CREATE CONSTRAINT TRIGGER leases_rooms_free_update AFTER UPDATE ON leases DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NOT NEW.deleted AND (OLD.deleted OR NEW.room_id IS DISTINCT FROM OLD.room_id
                    OR NEW.term_from < OLD.term_from OR COALESCE(NEW.term_to, 'infinity') > COALESCE(OLD.term_to, 'infinity')))
                EXECUTE FUNCTION check_lease_rooms_free();

            CREATE CONSTRAINT TRIGGER lease_rooms_free_insert AFTER INSERT ON lease_rooms DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NOT NEW.deleted) EXECUTE FUNCTION check_lease_rooms_free();

            CREATE CONSTRAINT TRIGGER lease_rooms_free_update AFTER UPDATE ON lease_rooms DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NOT NEW.deleted AND (OLD.deleted OR NEW.room_id <> OLD.room_id OR NEW.lease_id <> OLD.lease_id))
                EXECUTE FUNCTION check_lease_rooms_free();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER leases_rooms_free_insert ON leases;
            DROP TRIGGER leases_rooms_free_update ON leases;
            DROP TRIGGER lease_rooms_free_insert ON lease_rooms;
            DROP TRIGGER lease_rooms_free_update ON lease_rooms;
            DROP FUNCTION check_lease_rooms_free();
            """);
    }
}
