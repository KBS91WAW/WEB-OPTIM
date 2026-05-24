-- =============================================================================
-- WarehouseX – OPTIMIZATIONS: Indexes + Rewritten Queries
-- Run AFTER 03_unoptimized_queries.sql (schema + data must already exist)
--
-- Structure of this file
--   PART A – Index Creation  (one-time DDL applied to the database)
--   PART B – Optimized Queries  (drop-in replacements for the U-* queries)
-- =============================================================================


-- =============================================================================
-- PART A  –  INDEX CREATION
-- =============================================================================
-- Naming convention:  idx_<table>_<column(s)>
-- All indexes are created CONCURRENTLY in production to avoid table locks.
-- During this demo they are created without CONCURRENTLY for simplicity.
-- ---------------------------------------------------------------------------

-- ---- orders ----------------------------------------------------------------

-- O-IDX-1: Covers date-range filters (replaces full table scans in U-1, U-3, U-8, U-9)
CREATE INDEX IF NOT EXISTS idx_orders_order_date
    ON orders (order_date);

-- O-IDX-2: Covers status equality filters (U-2, U-7) and partial scans
CREATE INDEX IF NOT EXISTS idx_orders_status
    ON orders (status);

-- O-IDX-3: Composite – covers the common query pattern (status, order_date, total_amount)
--           A covering index lets the planner answer common dashboard queries
--           with an Index-Only Scan (no heap access).
CREATE INDEX IF NOT EXISTS idx_orders_status_date_amount
    ON orders (status, order_date, total_amount);

-- O-IDX-4: FK index – supports JOIN orders → customers (U-6, U-9)
CREATE INDEX IF NOT EXISTS idx_orders_customer_id
    ON orders (customer_id);

-- ---- order_items -----------------------------------------------------------

-- O-IDX-5: FK index – critical for every JOIN from orders to order_items (U-2, U-5, U-9, U-10)
CREATE INDEX IF NOT EXISTS idx_order_items_order_id
    ON order_items (order_id);

-- O-IDX-6: FK index – supports JOIN order_items → products (U-5, U-9, U-10)
CREATE INDEX IF NOT EXISTS idx_order_items_product_id
    ON order_items (product_id);

-- O-IDX-7: Composite covering index for aggregation queries (U-10)
--           Includes quantity and unit_price so SUM can be resolved from the
--           index without touching the heap (Index-Only Scan).
CREATE INDEX IF NOT EXISTS idx_order_items_product_qty_price
    ON order_items (product_id, quantity, unit_price);

-- ---- products --------------------------------------------------------------

-- O-IDX-8: FK index – supports JOIN products → suppliers (U-9)
CREATE INDEX IF NOT EXISTS idx_products_supplier_id
    ON products (supplier_id);

-- O-IDX-9: B-tree on category for equality filters
CREATE INDEX IF NOT EXISTS idx_products_category
    ON products (category);

-- O-IDX-10: Full-text search index – replaces LIKE '%...%' pattern (U-4)
--            tsvector stores pre-parsed lexemes; GIN is optimal for full-text.
ALTER TABLE products ADD COLUMN IF NOT EXISTS name_tsv tsvector
    GENERATED ALWAYS AS (to_tsvector('english', name)) STORED;

CREATE INDEX IF NOT EXISTS idx_products_name_fts
    ON products USING GIN (name_tsv);

-- ---- customers -------------------------------------------------------------

-- O-IDX-11: B-tree on city – used in U-6 (WHERE city = 'Warsaw')
CREATE INDEX IF NOT EXISTS idx_customers_city
    ON customers (city);

-- O-IDX-12: B-tree on email – frequent point-lookup column
CREATE INDEX IF NOT EXISTS idx_customers_email
    ON customers (email);

-- ---- inventory -------------------------------------------------------------

-- O-IDX-13: Supports queries filtering inventory by warehouse
CREATE INDEX IF NOT EXISTS idx_inventory_warehouse_id
    ON inventory (warehouse_id);

-- O-IDX-14: Covers "recently updated stock" queries
CREATE INDEX IF NOT EXISTS idx_inventory_last_updated
    ON inventory (last_updated DESC);

-- Run ANALYZE so the planner picks up the new statistics immediately
ANALYZE orders;
ANALYZE order_items;
ANALYZE products;
ANALYZE customers;
ANALYZE inventory;


-- =============================================================================
-- PART B  –  OPTIMIZED QUERIES
-- =============================================================================


-- =============================================================================
-- QUERY O-1  |  Replaces U-1
-- Optimization: project only required columns; index on order_date enables
--               an Index Scan instead of Seq Scan.
-- =============================================================================

SELECT
    order_id,
    customer_id,
    order_date,
    status,
    total_amount          -- NOT selecting shipping_address TEXT or created_at
FROM orders
WHERE order_date >= '2024-01-01'
  AND order_date <  '2025-01-01';
-- Result: Index Scan using idx_orders_order_date on orders
--         Width drops from ~300 bytes/row to ~40 bytes/row → far less I/O.


-- =============================================================================
-- QUERY O-2  |  Replaces U-2
-- Optimization: single-pass aggregation via GROUP BY JOIN instead of two
--               correlated subqueries per row. Also uses idx_order_items_order_id
--               and idx_orders_status to narrow the driving set first.
-- =============================================================================

SELECT
    o.order_id,
    o.order_date,
    o.status,
    COUNT(oi.item_id)              AS item_count,
    SUM(oi.quantity * oi.unit_price) AS calculated_total
FROM orders o
JOIN order_items oi ON oi.order_id = o.order_id   -- uses idx_order_items_order_id
WHERE o.status = 'PENDING'                         -- uses idx_orders_status
GROUP BY o.order_id, o.order_date, o.status;
-- Result: Index Scan on orders (status) → Hash Join with order_items index scan.
--         Single aggregation pass; no repeated sub-scans.


-- =============================================================================
-- QUERY O-3  |  Replaces U-3
-- Optimization: replace EXTRACT() with a date range that allows the B-tree
--               index on order_date to be used. Uses UNION ALL across years
--               to cover all January months without disabling the index.
-- =============================================================================

-- Approach A – explicit range list (best when year range is known / bounded)
SELECT order_id, order_date, status, total_amount
FROM orders
WHERE order_date BETWEEN '2022-01-01' AND '2022-01-31'

UNION ALL

SELECT order_id, order_date, status, total_amount
FROM orders
WHERE order_date BETWEEN '2023-01-01' AND '2023-01-31'

UNION ALL

SELECT order_id, order_date, status, total_amount
FROM orders
WHERE order_date BETWEEN '2024-01-01' AND '2024-01-31'

UNION ALL

SELECT order_id, order_date, status, total_amount
FROM orders
WHERE order_date BETWEEN '2025-01-01' AND '2025-01-31';

-- Approach B – portable SARGable expression using date_part on boundaries only
--              (works when the year range is large / dynamic)
-- SELECT order_id, order_date, status, total_amount
-- FROM orders
-- WHERE order_date >= DATE_TRUNC('year', order_date)   -- still non-SARGable
-- Better: generate the ranges in the application layer and pass as parameters.

-- Result (Approach A): Four separate Index Scans on idx_orders_order_date,
--                      each reading only ~41 000 rows (≈ 500k / 12 months).


-- =============================================================================
-- QUERY O-4  |  Replaces U-4
-- Optimization: use the GIN full-text index instead of LIKE '%...%'.
--               to_tsquery converts the search term to a lexeme.
-- =============================================================================

SELECT
    product_id,
    name,
    category,
    price,
    stock_qty
FROM products
WHERE name_tsv @@ to_tsquery('english', 'Cable');
-- Result: Bitmap Index Scan using idx_products_name_fts.
--         Lookup time goes from O(n) table scan to O(log n) index lookup.

-- For substring/partial matches that really do need LIKE, use pg_trgm:
-- CREATE EXTENSION IF NOT EXISTS pg_trgm;
-- CREATE INDEX idx_products_name_trgm ON products USING GIN (name gin_trgm_ops);
-- WHERE name ILIKE '%Cable%';  -- now uses the trigram GIN index


-- =============================================================================
-- QUERY O-5  |  Replaces U-5
-- Optimization: explicit INNER JOIN syntax makes the join intent unambiguous
--               and allows the planner to choose the optimal join strategy.
--               idx_order_items_product_id enables an efficient nested-loop
--               or hash join instead of a Cartesian scan.
-- =============================================================================

SELECT
    oi.item_id,
    oi.order_id,
    p.name,
    p.category,
    oi.quantity,
    oi.unit_price
FROM order_items oi
INNER JOIN products p ON p.product_id = oi.product_id   -- explicit join predicate
WHERE oi.quantity > 5;
-- Result: Index Scan on idx_order_items_product_id → Hash Join with products.
--         No intermediate Cartesian product is ever materialised.


-- =============================================================================
-- QUERY O-6  |  Replaces U-6
-- Optimization: use a single-pass lateral / window query instead of two
--               correlated subqueries per customer row.
--               idx_customers_city reduces the driving set; idx_orders_customer_id
--               makes the aggregation join efficient.
-- =============================================================================

SELECT
    c.customer_id,
    c.first_name,
    c.last_name,
    c.email,
    agg.last_order_date,
    agg.total_orders
FROM customers c
JOIN (
    -- Single aggregation pass over orders, grouped by customer
    SELECT
        customer_id,
        MAX(order_date) AS last_order_date,
        COUNT(*)        AS total_orders
    FROM orders
    GROUP BY customer_id
) agg ON agg.customer_id = c.customer_id          -- uses idx_orders_customer_id
WHERE c.city = 'Warsaw';                           -- uses idx_customers_city
-- Result: Index Scan on customers (city) → Hash Join with orders aggregate.
--         One pass through orders total, not one pass per customer.


-- =============================================================================
-- QUERY O-7  |  Replaces U-7
-- Optimization: replace OR with UNION ALL so each branch can use the index
--               on (status). Then add a filter on total_amount.
--               Alternatively, use IN() which the planner can expand to
--               an index scan with a bitmap OR.
-- =============================================================================

-- Preferred: IN() – planner uses Bitmap Index Scan with OR merge on status index
SELECT
    order_id,
    customer_id,
    order_date,
    status,
    total_amount
FROM orders
WHERE status IN ('PENDING', 'CANCELLED')
  AND total_amount > 500;
-- Result: Bitmap Index Scan on idx_orders_status_date_amount
--         (both status values merged via BitmapOr), then filtered on total_amount.

-- Alternative – UNION ALL (guarantees two separate index scans, always index-safe):
-- SELECT order_id, customer_id, order_date, status, total_amount
-- FROM orders WHERE status = 'PENDING'   AND total_amount > 500
-- UNION ALL
-- SELECT order_id, customer_id, order_date, status, total_amount
-- FROM orders WHERE status = 'CANCELLED' AND total_amount > 500;


-- =============================================================================
-- QUERY O-8  |  Replaces U-8
-- Optimization: avoid wrapping order_date in DATE_TRUNC inside the WHERE clause.
--               Pre-compute month boundaries outside the query (application layer
--               or CTE), then use a SARGable range filter so the index fires.
--               The GROUP BY still uses DATE_TRUNC but now only on the already-
--               filtered (small) result set.
-- =============================================================================

WITH date_range AS (
    -- Boundaries computed once; SARGable range lets the index do the heavy lifting
    SELECT
        DATE_TRUNC('month', NOW()) - INTERVAL '11 months' AS start_date,
        DATE_TRUNC('month', NOW()) + INTERVAL '1 month'   AS end_date
)
SELECT
    DATE_TRUNC('month', order_date::timestamp) AS month,
    COUNT(*)                                    AS order_count,
    SUM(total_amount)                           AS revenue
FROM orders, date_range
WHERE order_date >= date_range.start_date::date
  AND order_date <  date_range.end_date::date
  AND status     != 'CANCELLED'
GROUP BY DATE_TRUNC('month', order_date::timestamp)
HAVING SUM(total_amount) > 10000
ORDER BY month DESC;
-- Result: Index Scan on idx_orders_order_date (bounded range, ~1/3 of table),
--         then HashAggregate over only the matching rows — not the full table.


-- =============================================================================
-- QUERY O-9  |  Replaces U-9
-- Optimization:
--   1. Use explicit INNER JOIN syntax for clarity and correct join ordering.
--   2. All FK join columns now have indexes (O-IDX-4, O-IDX-5, O-IDX-6, O-IDX-8).
--   3. Narrow with the SARGable date range first (uses idx_orders_order_date),
--      so the planner starts with a small driving set (~1/3 of orders table)
--      before joining to the other tables.
--   4. Project only the columns actually needed (no SELECT *).
-- =============================================================================

SELECT
    o.order_id,
    o.order_date,
    o.status,
    c.first_name || ' ' || c.last_name AS customer_name,
    c.email,
    p.name                              AS product_name,
    p.category,
    s.name                              AS supplier_name,
    oi.quantity,
    oi.unit_price,
    oi.quantity * oi.unit_price         AS line_total
FROM orders o
INNER JOIN customers   c  ON c.customer_id  = o.customer_id      -- idx_orders_customer_id
INNER JOIN order_items oi ON oi.order_id    = o.order_id         -- idx_order_items_order_id
INNER JOIN products    p  ON p.product_id   = oi.product_id      -- idx_order_items_product_id
INNER JOIN suppliers   s  ON s.supplier_id  = p.supplier_id      -- idx_products_supplier_id
WHERE o.order_date >= '2024-01-01'
  AND o.order_date <  '2025-01-01';                              -- idx_orders_order_date
-- Result: Index Scan on orders (order_date) → series of Hash/Merge Joins,
--         each side driven by an index. No Seq Scans on large tables.


-- =============================================================================
-- QUERY O-10  |  Replaces U-10
-- Optimization:
--   1. Explicit INNER JOIN replaces the implicit comma join.
--   2. idx_order_items_product_qty_price is a covering index – the aggregate
--      SUM(quantity) and SUM(quantity * unit_price) can be computed from the
--      index alone (Index-Only Scan), without touching the heap.
--   3. The LIMIT 10 is applied after the planner-chosen aggregation strategy,
--      but the sort only needs to process (number of distinct products = 10 000)
--      rows rather than the full 1 500 000 item rows.
-- =============================================================================

SELECT
    p.product_id,
    p.name,
    p.category,
    SUM(oi.quantity)                   AS total_units_sold,
    SUM(oi.quantity * oi.unit_price)   AS total_revenue
FROM order_items oi
INNER JOIN products p ON p.product_id = oi.product_id    -- idx_order_items_product_id
GROUP BY p.product_id, p.name, p.category
ORDER BY total_revenue DESC
LIMIT 10;
-- Result: Index-Only Scan on idx_order_items_product_qty_price
--         → HashAggregate (10 000 groups, far less memory than full row scans)
--         → Sort (10 000 rows, not 1 500 000) → Limit 10.
