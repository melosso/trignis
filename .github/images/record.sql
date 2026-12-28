CREATE SCHEMA web;

CREATE TABLE items (sku text PRIMARY KEY, name text NOT NULL, price numeric(10,2) NOT NULL, stock int NOT NULL);
CREATE TABLE customers (id int PRIMARY KEY, name text NOT NULL, city text NOT NULL);
CREATE TABLE orders (id int PRIMARY KEY, customer_id int NOT NULL REFERENCES customers, status text NOT NULL, total numeric(10,2) NOT NULL);

CREATE TABLE outbox (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    xact_id xid8 NOT NULL DEFAULT pg_current_xact_id(),
    source text NOT NULL,
    operation char(1) NOT NULL,
    data jsonb NOT NULL
);

CREATE FUNCTION capture() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO outbox (source, operation, data)
    VALUES (TG_TABLE_NAME, left(TG_OP, 1), CASE TG_OP WHEN 'DELETE' THEN to_jsonb(OLD) ELSE to_jsonb(NEW) END);
    RETURN NULL;
END $$;

CREATE TRIGGER capture AFTER INSERT OR UPDATE OR DELETE ON items FOR EACH ROW EXECUTE FUNCTION capture();
CREATE TRIGGER capture AFTER INSERT OR UPDATE OR DELETE ON customers FOR EACH ROW EXECUTE FUNCTION capture();
CREATE TRIGGER capture AFTER INSERT OR UPDATE OR DELETE ON orders FOR EACH ROW EXECUTE FUNCTION capture();

-- Same contract as Source/SQL/02-stored-procedure.postgres.table.sql
CREATE FUNCTION web.changes(source_name text, payload json) RETURNS json LANGUAGE plpgsql AS $$
DECLARE
    from_version bigint := COALESCE((payload ->> 'fromVersion')::bigint, 0);
    seeding boolean := COALESCE(payload ->> 'mode', 'sync') = 'seed';
    horizon xid8 := pg_snapshot_xmin(pg_current_snapshot());
    max_version bigint;
    changes json;
BEGIN
    SELECT COALESCE(MAX(xact_id::text::bigint), from_version) INTO max_version
      FROM outbox WHERE source = source_name AND xact_id < horizon;
    SELECT COALESCE(json_agg(jsonb_build_object('$operation', operation, '$version', xact_id::text::bigint) || data ORDER BY id), '[]') INTO changes
      FROM outbox WHERE source = source_name AND NOT seeding AND xact_id::text::bigint > from_version AND xact_id < horizon;
    RETURN json_build_object(
        'Metadata', json_build_object('Sync', json_build_object('Version', max_version, 'Type', CASE WHEN from_version = 0 AND NOT seeding THEN 'Full' ELSE 'Diff' END, 'ReasonCode', 0)),
        'Data', changes);
END $$;

CREATE FUNCTION web.get_items_sync(payload json) RETURNS json LANGUAGE sql AS $$ SELECT web.changes('items', payload) $$;
CREATE FUNCTION web.get_customers_sync(payload json) RETURNS json LANGUAGE sql AS $$ SELECT web.changes('customers', payload) $$;
CREATE FUNCTION web.get_orders_sync(payload json) RETURNS json LANGUAGE sql AS $$ SELECT web.changes('orders', payload) $$;

INSERT INTO items VALUES ('CB-2041', 'USB-C cable 2 m', 21.95, 180), ('HB-1007', 'USB hub 7-port', 48.50, 34), ('MN-2700', 'Monitor 27 inch', 289.00, 12);
INSERT INTO customers VALUES (100, 'Global Innovations B.V.', 'Rotterdam'), (200, 'Müller & Söhne GmbH', 'Hamburg');
INSERT INTO orders VALUES (1001, 100, 'Ready', 337.50), (1002, 200, 'Ready', 578.00);
