-- =============================================================================
-- WarehouseX – Sample Data Population
-- Generates realistic volumes to make performance differences observable.
-- Run AFTER 01_schema.sql
-- =============================================================================

-- ---------------------------------------------------------------------------
-- Suppliers (50 rows)
-- ---------------------------------------------------------------------------
INSERT INTO suppliers (name, contact_email, phone, country, lead_time_days)
SELECT
    'Supplier_' || i,
    'contact' || i || '@supplier' || i || '.com',
    '+1-555-' || LPAD(i::text, 7, '0'),
    (ARRAY['USA','Germany','China','Poland','Japan','UK','France','Brazil'])[1 + (i % 8)],
    3 + (i % 14)
FROM generate_series(1, 50) AS s(i);

-- ---------------------------------------------------------------------------
-- Warehouses (10 rows)
-- ---------------------------------------------------------------------------
INSERT INTO warehouses (name, location, capacity)
VALUES
    ('Warsaw Central',     'ul. Przemysłowa 1, Warsaw, PL',     50000),
    ('Gdansk Port Hub',    'Portowa 12, Gdansk, PL',            35000),
    ('Poznan West',        'Logistyczna 5, Poznan, PL',         28000),
    ('Krakow South',       'Fabryczna 33, Krakow, PL',         22000),
    ('Wroclaw East',       'Magazynowa 7, Wroclaw, PL',         18000),
    ('Berlin North',       'Lagerstraße 9, Berlin, DE',         40000),
    ('Frankfurt Freight',  'Frachtweg 4, Frankfurt, DE',        55000),
    ('Chicago IL',         '1200 Industrial Dr, Chicago, USA',  60000),
    ('NYC Distribution',   '500 Harbor Blvd, New York, USA',    45000),
    ('London Heathrow',    'Cargo Rd 3, Heathrow, UK',         30000);

-- ---------------------------------------------------------------------------
-- Products (10 000 rows)
-- ---------------------------------------------------------------------------
INSERT INTO products (name, category, price, stock_qty, supplier_id, sku)
SELECT
    'Product_' || i                                      AS name,
    (ARRAY[
        'Electronics','Apparel','Furniture','Automotive',
        'Food & Beverage','Sporting Goods','Health & Beauty',
        'Tools & Hardware','Office Supplies','Toys'
    ])[1 + (i % 10)]                                     AS category,
    ROUND((5 + random() * 2000)::numeric, 2)             AS price,
    (random() * 500)::int                                AS stock_qty,
    1 + (i % 50)                                         AS supplier_id,
    'SKU-' || LPAD(i::text, 6, '0')                      AS sku
FROM generate_series(1, 10000) AS s(i);

-- ---------------------------------------------------------------------------
-- Customers (100 000 rows)
-- ---------------------------------------------------------------------------
INSERT INTO customers (first_name, last_name, email, phone, city, country)
SELECT
    'First'  || i,
    'Last'   || i,
    'user'   || i || '@mail.com',
    '+48-' || LPAD(i::text, 9, '0'),
    (ARRAY['Warsaw','Krakow','Gdansk','Poznan','Wroclaw',
           'Berlin','Frankfurt','London','New York','Chicago'])[1 + (i % 10)],
    (ARRAY['PL','PL','PL','PL','PL','DE','DE','UK','USA','USA'])[1 + (i % 10)]
FROM generate_series(1, 100000) AS s(i);

-- ---------------------------------------------------------------------------
-- Orders (500 000 rows, spread across 3 years)
-- ---------------------------------------------------------------------------
INSERT INTO orders (customer_id, order_date, status, total_amount, shipping_address)
SELECT
    1 + (i % 100000),
    CURRENT_DATE - (random() * 1095)::int,            -- up to 3 years back
    (ARRAY['PENDING','PROCESSING','SHIPPED','DELIVERED','CANCELLED'])[1 + (i % 5)],
    0,                                                 -- will be updated below
    'Shipping address for customer ' || (i % 100000)
FROM generate_series(1, 500000) AS s(i);

-- ---------------------------------------------------------------------------
-- Order Items (≈ 1 500 000 rows, avg 3 items per order)
-- ---------------------------------------------------------------------------
INSERT INTO order_items (order_id, product_id, quantity, unit_price)
SELECT
    1 + (i % 500000),
    1 + (i % 10000),
    1 + (i % 10),
    p.price
FROM generate_series(1, 1500000) AS s(i)
JOIN products p ON p.product_id = (1 + (i % 10000));

-- Update order totals (denormalised for reporting performance)
UPDATE orders o
SET total_amount = sub.total
FROM (
    SELECT order_id, SUM(quantity * unit_price) AS total
    FROM order_items
    GROUP BY order_id
) sub
WHERE o.order_id = sub.order_id;

-- ---------------------------------------------------------------------------
-- Inventory (product × warehouse combinations – ~50 000 rows)
-- ---------------------------------------------------------------------------
INSERT INTO inventory (product_id, warehouse_id, quantity, last_updated)
SELECT
    p.product_id,
    w.warehouse_id,
    (random() * 200)::int,
    NOW() - (random() * 180 || ' days')::interval
FROM products p
CROSS JOIN warehouses w
WHERE (p.product_id + w.warehouse_id) % 5 = 0;   -- ~20% of combinations

-- Collect statistics so the planner has up-to-date info
ANALYZE suppliers;
ANALYZE warehouses;
ANALYZE products;
ANALYZE customers;
ANALYZE orders;
ANALYZE order_items;
ANALYZE inventory;
