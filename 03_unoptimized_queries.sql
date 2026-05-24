-- =============================================================================
-- WarehouseX – UNOPTIMIZED Queries (Baseline)
-- Run AFTER 01_schema.sql and 02_sample_data.sql
--
-- Each query is labelled with the specific anti-pattern it demonstrates.
-- These are the queries that Copilot flagged as problematic during review.
-- =============================================================================


-- =============================================================================
-- QUERY U-1  |  Anti-pattern: SELECT *  +  full sequential scan
-- =============================================================================
-- Business need: Get all orders placed in 2024.
-- Problem:       Selects every column including large TEXT fields (shipping_address)
--                even when only a summary is needed. Forces a full sequential scan
--                on the 500 000-row orders table because order_date has no index.
-- Expected cost: Seq Scan on orders (cost=0 .. ~25 000+ rows, wide row width)
-- ---------------------------------------------------------------------------

SELECT *
FROM orders
WHERE order_date >= '2024-01-01'
  AND order_date <  '2025-01-01';


-- =============================================================================
-- QUERY U-2  |  Anti-pattern: Correlated subquery executed once per row
-- =============================================================================
-- Business need: List every order together with its total item count and value.
-- Problem:       For each of the 500 000 orders the database re-executes a
--                full scan of order_items to compute COUNT and SUM.
--                That is 500 000 × (full scan of ~1 500 000 rows) = catastrophic.
-- Expected cost: Nested Loop, inner Seq Scan on order_items repeated per row.
-- ---------------------------------------------------------------------------

SELECT
    o.order_id,
    o.order_date,
    o.status,
    (SELECT COUNT(*)
     FROM order_items oi
     WHERE oi.order_id = o.order_id) AS item_count,
    (SELECT SUM(oi.quantity * oi.unit_price)
     FROM order_items oi
     WHERE oi.order_id = o.order_id) AS calculated_total
FROM orders o
WHERE o.status = 'PENDING';


-- =============================================================================
-- QUERY U-3  |  Anti-pattern: Function wrapping an indexed column in WHERE
-- =============================================================================
-- Business need: Find all orders placed in January of any year.
-- Problem:       EXTRACT() applied to order_date prevents the planner from
--                using any index on that column. The whole table is scanned.
--                Even if an index on order_date existed, it could not be used here.
-- Expected cost: Seq Scan, filter applied to every row.
-- ---------------------------------------------------------------------------

SELECT
    order_id,
    order_date,
    status,
    total_amount
FROM orders
WHERE EXTRACT(MONTH FROM order_date) = 1;


-- =============================================================================
-- QUERY U-4  |  Anti-pattern: Leading wildcard LIKE defeats B-tree index
-- =============================================================================
-- Business need: Search products whose name contains the word "Cable".
-- Problem:       '%Cable%' cannot use a standard B-tree index because the leading
--                wildcard means the planner does not know which index leaf to start
--                from. Forces a full sequential scan of the 10 000-row products table
--                (and will get much worse as catalogue grows).
-- Expected cost: Seq Scan on products, LIKE filter per row.
-- ---------------------------------------------------------------------------

SELECT
    product_id,
    name,
    category,
    price,
    stock_qty
FROM products
WHERE name LIKE '%Cable%';


-- =============================================================================
-- QUERY U-5  |  Anti-pattern: Implicit cross-product (missing JOIN condition)
-- =============================================================================
-- Business need: Retrieve order items with matching product details.
-- Problem:       Old-style comma join without an explicit join predicate creates
--                a Cartesian product (order_items × products), then filters.
--                With 1 500 000 order_items and 10 000 products the intermediate
--                result is 15 000 000 000 rows before the WHERE reduces it.
-- Expected cost: Hash Join or Nested Loop — but plan may choose a full cross scan.
-- ---------------------------------------------------------------------------

SELECT
    oi.item_id,
    oi.order_id,
    p.name,
    p.category,
    oi.quantity,
    oi.unit_price
FROM order_items oi, products p          -- comma join: implicit cross product risk
WHERE p.product_id = oi.product_id       -- filter applied after full cross
  AND oi.quantity > 5;


-- =============================================================================
-- QUERY U-6  |  Anti-pattern: N+1 simulation – repeated single-row lookups
-- =============================================================================
-- Business need: For each customer in Warsaw, show their most recent order.
-- Problem:       The inner correlated subquery runs once for every Warsaw customer
--                (~10 000 rows).  Each sub-execution does a full sequential scan
--                of orders (500 000 rows) and a sequential scan of order_items
--                to aggregate. Scales as O(customers × orders).
-- Expected cost: Seq Scan customers → per row: Seq Scan orders → Seq Scan items.
-- ---------------------------------------------------------------------------

SELECT
    c.customer_id,
    c.first_name,
    c.last_name,
    c.email,
    (SELECT MAX(o.order_date)
     FROM orders o
     WHERE o.customer_id = c.customer_id) AS last_order_date,
    (SELECT COUNT(*)
     FROM orders o
     WHERE o.customer_id = c.customer_id) AS total_orders
FROM customers c
WHERE c.city = 'Warsaw';


-- =============================================================================
-- QUERY U-7  |  Anti-pattern: Non-SARGable OR on a non-indexed column
-- =============================================================================
-- Business need: Find PENDING or CANCELLED orders with high value.
-- Problem:       status column has no index. Even with an index, OR across
--                different values often prevents index usage, forcing a full
--                sequential scan. Additionally OR on high-cardinality predicates
--                cannot be merged into a single range scan.
-- Expected cost: Seq Scan on orders, filter (status = 'PENDING' OR status = 'CANCELLED').
-- ---------------------------------------------------------------------------

SELECT
    order_id,
    customer_id,
    order_date,
    status,
    total_amount
FROM orders
WHERE (status = 'PENDING' OR status = 'CANCELLED')
  AND total_amount > 500;


-- =============================================================================
-- QUERY U-8  |  Anti-pattern: Aggregation without covering index + HAVING filter
-- =============================================================================
-- Business need: Monthly revenue report for the past 12 months.
-- Problem:       DATE_TRUNC on order_date prevents index use (same as EXTRACT).
--                The full orders table is scanned, grouped in memory, then
--                filtered by HAVING. No covering index exists to satisfy the
--                aggregation without reading the heap.
-- Expected cost: Seq Scan → Sort/HashAggregate → Filter (HAVING).
-- ---------------------------------------------------------------------------

SELECT
    DATE_TRUNC('month', order_date::timestamp) AS month,
    COUNT(*)                                    AS order_count,
    SUM(total_amount)                           AS revenue
FROM orders
WHERE status != 'CANCELLED'
GROUP BY DATE_TRUNC('month', order_date::timestamp)
HAVING SUM(total_amount) > 10000
ORDER BY month DESC;


-- =============================================================================
-- QUERY U-9  |  Anti-pattern: Multi-table join on un-indexed foreign keys
-- =============================================================================
-- Business need: Full order manifest – order + items + product + supplier details.
-- Problem:       Five-table join where none of the foreign key columns
--                (orders.customer_id, order_items.order_id, order_items.product_id,
--                products.supplier_id) have explicit indexes (PostgreSQL creates them
--                for PRIMARY KEY but NOT for FK columns on the child side).
--                The planner is forced into sequential scans and expensive hash joins
--                with large intermediate materialised result sets.
-- Expected cost: Multiple Seq Scans, large Hash Join nodes, high memory usage.
-- ---------------------------------------------------------------------------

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
    (oi.quantity * oi.unit_price)       AS line_total
FROM orders         o,
     customers      c,
     order_items    oi,
     products       p,
     suppliers      s
WHERE o.customer_id  = c.customer_id
  AND oi.order_id    = o.order_id
  AND oi.product_id  = p.product_id
  AND p.supplier_id  = s.supplier_id
  AND o.order_date BETWEEN '2024-01-01' AND '2024-12-31';


-- =============================================================================
-- QUERY U-10  |  Anti-pattern: Top-N without index + filesort on large table
-- =============================================================================
-- Business need: Dashboard widget – top 10 best-selling products of all time.
-- Problem:       Aggregates all 1 500 000 order_item rows (full scan), builds
--                the entire grouped result in memory/temp storage, then sorts
--                the full result set before cutting to TOP 10.
--                No partial-aggregation shortcut is possible without an index.
-- Expected cost: Seq Scan order_items → HashAggregate (all groups) → Sort → Limit.
-- ---------------------------------------------------------------------------

SELECT
    p.product_id,
    p.name,
    p.category,
    SUM(oi.quantity)                   AS total_units_sold,
    SUM(oi.quantity * oi.unit_price)   AS total_revenue
FROM order_items oi, products p
WHERE p.product_id = oi.product_id
GROUP BY p.product_id, p.name, p.category
ORDER BY total_revenue DESC
LIMIT 10;
