# 1. Strategic Plan Document – WarehouseX Query Optimization Recommendations

## Scope

These recommendations cover the `Products`/`Orders` query analysed in `ProvidedSQL.md`
and extend to the broader WarehouseX schema. Each recommendation includes the rationale,
the exact SQL to apply it, and the expected performance impact.

---

## Part 1 – Indexing Strategies

### 1.1 Index every foreign-key child column

**Rule:** PostgreSQL (and most RDBMS) automatically creates an index on a **primary key**
but does **not** create one on the referencing (child) side of a foreign key.
Every `JOIN` on an un-indexed FK column causes a full sequential scan of the child table.

Apply to the WarehouseX schema:

```sql
-- Orders → Products
CREATE INDEX IF NOT EXISTS idx_orders_product_id
    ON Orders (ProductID);

-- order_items → orders (already covered in main schema file, repeated for completeness)
CREATE INDEX IF NOT EXISTS idx_order_items_order_id
    ON order_items (order_id);

-- order_items → products
CREATE INDEX IF NOT EXISTS idx_order_items_product_id
    ON order_items (product_id);

-- products → suppliers
CREATE INDEX IF NOT EXISTS idx_products_supplier_id
    ON products (supplier_id);

-- orders → customers
CREATE INDEX IF NOT EXISTS idx_orders_customer_id
    ON orders (customer_id);
```

**Impact:** Turns O(n) sequential scans into O(log n) index lookups for every join.
On a 500 000-row `Orders` table a single missing FK index can add seconds per query.

---

### 1.2 Covering indexes for the hottest query patterns

A **covering index** includes all columns a query reads, allowing an **Index-Only Scan**
— the database never touches the heap (main table storage). This is the single biggest
I/O win available short of caching.

```sql
-- Covers: WHERE Category = ? → returns ProductID, ProductName without heap access
CREATE INDEX IF NOT EXISTS idx_products_category_covering
    ON Products (Category, ProductID, ProductName);

-- Covers: JOIN on ProductID + SUM(Quantity) — full aggregation from the index
CREATE INDEX IF NOT EXISTS idx_orders_product_quantity
    ON Orders (ProductID, Quantity);

-- Covers: status filter + date range + total_amount (dashboard queries)
CREATE INDEX IF NOT EXISTS idx_orders_status_date_amount
    ON orders (status, order_date, total_amount);

-- Covers: top-selling products aggregation (product_id + qty + price from index only)
CREATE INDEX IF NOT EXISTS idx_order_items_product_qty_price
    ON order_items (product_id, quantity, unit_price);
```

**When to use:** Any query whose `SELECT`, `WHERE`, `GROUP BY`, and `ORDER BY` columns
all fit within one index. Check with `EXPLAIN` — look for "Index Only Scan" and
"Heap Fetches: 0".

---

### 1.3 Partial indexes for high-frequency filtered queries

A **partial index** only indexes rows that satisfy a condition. It is smaller, faster
to build, and more cache-friendly than a full index when queries always filter on a
known constant value.

```sql
-- Index only PENDING orders — used by the order-processing service on every poll
CREATE INDEX IF NOT EXISTS idx_orders_pending
    ON orders (order_date, customer_id)
    WHERE status = 'PENDING';

-- Index only Electronics products — used by the sales dashboard
CREATE INDEX IF NOT EXISTS idx_products_electronics
    ON Products (ProductID, ProductName)
    WHERE Category = 'Electronics';

-- Index only non-cancelled orders for revenue aggregations
CREATE INDEX IF NOT EXISTS idx_orders_active_date
    ON orders (order_date, total_amount)
    WHERE status != 'CANCELLED';
```

**When to use:** When a fixed `WHERE` value appears in the majority of queries against
a table and the matching rows are a small fraction of the total (high selectivity).

---

### 1.4 GIN full-text index for product name search

Standard B-tree indexes cannot use a leading-wildcard `LIKE '%term%'` pattern.
A GIN index on a stored `tsvector` column resolves this.

```sql
-- Add stored tsvector column (computed once, maintained automatically)
ALTER TABLE Products
    ADD COLUMN IF NOT EXISTS name_tsv tsvector
    GENERATED ALWAYS AS (to_tsvector('english', ProductName)) STORED;

-- GIN index on the tsvector
CREATE INDEX IF NOT EXISTS idx_products_name_fts
    ON Products USING GIN (name_tsv);
```

Usage:
```sql
-- Instead of: WHERE ProductName LIKE '%Cable%'
WHERE name_tsv @@ to_tsquery('english', 'Cable')
```

For substring/fuzzy matching, add a trigram index:
```sql
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE INDEX IF NOT EXISTS idx_products_name_trgm
    ON Products USING GIN (ProductName gin_trgm_ops);

-- Enables: WHERE ProductName ILIKE '%Cable%'  (now uses the trigram index)
```

---

### 1.5 Keep statistics current

Indexes are only useful if the query planner chooses them. The planner bases its
decisions on table statistics. Always run `ANALYZE` after bulk loads or schema changes:

```sql
ANALYZE Products;
ANALYZE Orders;
ANALYZE order_items;
ANALYZE customers;
```

In production, configure `autovacuum` to analyze frequently-updated tables more
aggressively:

```sql
ALTER TABLE orders SET (autovacuum_analyze_scale_factor = 0.01);  -- re-analyze after 1% change
ALTER TABLE order_items SET (autovacuum_analyze_scale_factor = 0.01);
```

---

## Part 2 – Query Restructuring Techniques

### 2.1 Make all predicates SARGable

A predicate is **SARGable** (Search ARGument Able) when the query planner can use
an index to evaluate it. The most common ways to accidentally disable an index:

| Non-SARGable (avoid) | SARGable replacement |
|---|---|
| `WHERE EXTRACT(MONTH FROM order_date) = 1` | `WHERE order_date BETWEEN '2024-01-01' AND '2024-01-31'` |
| `WHERE DATE_TRUNC('month', order_date) = '2024-01-01'` | `WHERE order_date >= '2024-01-01' AND order_date < '2024-02-01'` |
| `WHERE LOWER(email) = 'user@mail.com'` | Store emails lower-cased; or add index `ON customers (LOWER(email))` |
| `WHERE YEAR(order_date) = 2024` | `WHERE order_date >= '2024-01-01' AND order_date < '2025-01-01'` |
| `WHERE ProductName LIKE '%Cable%'` | Use `name_tsv @@ to_tsquery(…)` or trigram index |

Applied to the provided query — no function is currently wrapping a column in `WHERE`,
but the same principle would apply if the category were computed:
```sql
-- BAD
WHERE UPPER(p.Category) = 'ELECTRONICS'

-- GOOD (store category in consistent case, or add functional index)
WHERE p.Category = 'Electronics'
-- with: CREATE INDEX ON Products (Category)  -- case-sensitive, consistent data
```

---

### 2.2 Replace correlated subqueries with JOINs or CTEs

Correlated subqueries re-execute for every row of the outer query, producing O(n²)
behaviour. Always replace them with a single-pass derived table or CTE.

```sql
-- BAD: correlated subquery runs once per product
SELECT p.ProductName,
    (SELECT SUM(o.Quantity) FROM Orders o WHERE o.ProductID = p.ProductID) AS TotalSold
FROM Products p
WHERE p.Category = 'Electronics';

-- GOOD: single aggregation pass, then join
SELECT p.ProductName, agg.TotalSold
FROM Products p
INNER JOIN (
    SELECT ProductID, SUM(Quantity) AS TotalSold
    FROM Orders
    GROUP BY ProductID
) agg ON agg.ProductID = p.ProductID
WHERE p.Category = 'Electronics'
ORDER BY agg.TotalSold DESC;
```

---

### 2.3 Use explicit `INNER JOIN` syntax

Implicit comma joins (`FROM Orders o, Products p WHERE …`) are functionally equivalent
but carry correctness and maintainability risks:

- Accidentally omitting the join predicate creates a Cartesian product.
- The planner has less latitude in choosing join order when predicates and joins are
  mixed in the `WHERE` clause.

```sql
-- BAD
FROM Orders o, Products p
WHERE o.ProductID = p.ProductID AND p.Category = 'Electronics'

-- GOOD
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID
WHERE p.Category = 'Electronics'
```

---

### 2.4 Group by integer primary key, not VARCHAR

```sql
-- BAD: string hashing, risk of merging distinct products with the same name
GROUP BY p.ProductName

-- GOOD: integer hashing, unambiguous grouping
GROUP BY p.ProductID, p.ProductName
```

Adding `ProductID` to `GROUP BY` costs nothing (it is functionally dependent on itself)
and makes the query both faster and semantically correct.

---

### 2.5 Add `LIMIT` to `ORDER BY` when only top-N results are needed

```sql
-- BAD: sorts the entire result set even if only top 10 will be displayed
ORDER BY TotalSold DESC

-- GOOD: planner uses a Top-N heap sort (O(n log k) instead of O(n log n))
ORDER BY TotalSold DESC
LIMIT 10
```

---

### 2.6 Replace `OR` with `IN(…)` for equality lists

```sql
-- BAD: may prevent index usage depending on the planner version
WHERE status = 'PENDING' OR status = 'CANCELLED'

-- GOOD: planner expands to BitmapOr across index entries
WHERE status IN ('PENDING', 'CANCELLED')
```

---

### 2.7 Filter early, join late

Push the most selective filter as close to the base table as possible. If only
`'Electronics'` products are ever needed, filter them before joining to `Orders`:

```sql
-- Filter Products to Electronics first, then join — smaller intermediate set
WITH electronics AS (
    SELECT ProductID, ProductName
    FROM Products
    WHERE Category = 'Electronics'      -- index scan on idx_products_category_covering
)
SELECT e.ProductName, SUM(o.Quantity) AS TotalSold
FROM Orders o
INNER JOIN electronics e ON e.ProductID = o.ProductID
GROUP BY e.ProductID, e.ProductName
ORDER BY TotalSold DESC
LIMIT 10;
```

---

## Part 3 – Faster Aggregated Data Retrieval

### 3.1 Materialized views for expensive recurring aggregations

When the same aggregation is queried repeatedly (e.g., a sales dashboard refreshed
every minute), compute it once and store the result. A **materialized view** caches
the query result on disk.

```sql
CREATE MATERIALIZED VIEW IF NOT EXISTS mv_product_sales_by_category AS
SELECT
    p.Category,
    p.ProductID,
    p.ProductName,
    SUM(o.Quantity)                   AS total_units_sold,
    SUM(o.Quantity * o.UnitPrice)     AS total_revenue
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID
GROUP BY p.Category, p.ProductID, p.ProductName
WITH DATA;

-- Index the materialized view for fast category lookups
CREATE INDEX IF NOT EXISTS idx_mv_product_sales_category
    ON mv_product_sales_by_category (Category, total_revenue DESC);

-- Refresh on a schedule (e.g., via pg_cron) or after bulk inserts
REFRESH MATERIALIZED VIEW CONCURRENTLY mv_product_sales_by_category;
```

Query against the materialized view — sub-millisecond response:
```sql
SELECT ProductName, total_units_sold, total_revenue
FROM mv_product_sales_by_category
WHERE Category = 'Electronics'
ORDER BY total_revenue DESC
LIMIT 10;
```

**Trade-off:** Data is not real-time. Use `CONCURRENTLY` refresh to avoid locking
readers during the refresh. Schedule refresh frequency to match acceptable staleness.

---

### 3.2 Pre-aggregated summary tables (incremental approach)

For very high write volumes where even a materialized view refresh is too slow,
maintain a separate summary table updated by a trigger or application logic on every
`INSERT`/`UPDATE` to `Orders`.

```sql
-- Summary table
CREATE TABLE IF NOT EXISTS product_sales_summary (
    ProductID    INT           PRIMARY KEY REFERENCES Products (ProductID),
    TotalSold    BIGINT        NOT NULL DEFAULT 0,
    TotalRevenue NUMERIC(14,2) NOT NULL DEFAULT 0,
    LastUpdated  TIMESTAMP     NOT NULL DEFAULT NOW()
);

-- Trigger function to maintain the summary on order insert
CREATE OR REPLACE FUNCTION trg_update_sales_summary()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO product_sales_summary (ProductID, TotalSold, TotalRevenue, LastUpdated)
    VALUES (NEW.ProductID, NEW.Quantity, NEW.Quantity * NEW.UnitPrice, NOW())
    ON CONFLICT (ProductID) DO UPDATE
        SET TotalSold    = product_sales_summary.TotalSold    + EXCLUDED.TotalSold,
            TotalRevenue = product_sales_summary.TotalRevenue + EXCLUDED.TotalRevenue,
            LastUpdated  = NOW();
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_orders_after_insert
AFTER INSERT ON Orders
FOR EACH ROW EXECUTE FUNCTION trg_update_sales_summary();
```

Query — constant time regardless of `Orders` table size:
```sql
SELECT p.ProductName, s.TotalSold, s.TotalRevenue
FROM product_sales_summary s
INNER JOIN Products p ON p.ProductID = s.ProductID
WHERE p.Category = 'Electronics'
ORDER BY s.TotalRevenue DESC
LIMIT 10;
```

---

### 3.3 Window functions instead of self-joins for ranking

When the goal is to rank products within each category, a window function eliminates
the need for a self-join or a correlated subquery:

```sql
-- Rank products by revenue within their category — single pass
SELECT
    p.Category,
    p.ProductName,
    SUM(o.Quantity)               AS total_units_sold,
    SUM(o.Quantity * o.UnitPrice) AS total_revenue,
    RANK() OVER (
        PARTITION BY p.Category
        ORDER BY SUM(o.Quantity * o.UnitPrice) DESC
    ) AS category_rank
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID
GROUP BY p.Category, p.ProductID, p.ProductName;
```

Filter to top 3 per category using a CTE:
```sql
WITH ranked AS (
    SELECT
        p.Category,
        p.ProductName,
        SUM(o.Quantity * o.UnitPrice) AS total_revenue,
        RANK() OVER (
            PARTITION BY p.Category
            ORDER BY SUM(o.Quantity * o.UnitPrice) DESC
        ) AS rnk
    FROM Orders o
    INNER JOIN Products p ON p.ProductID = o.ProductID
    GROUP BY p.Category, p.ProductID, p.ProductName
)
SELECT Category, ProductName, total_revenue
FROM ranked
WHERE rnk <= 3
ORDER BY Category, rnk;
```

---

### 3.4 Use `FILTER` clause instead of conditional aggregation with `CASE`

When aggregating multiple subsets in one query, `FILTER` is cleaner and slightly
faster than wrapping values in `CASE WHEN … ELSE NULL END`:

```sql
-- BAD: CASE-based conditional aggregation
SELECT
    p.ProductName,
    SUM(CASE WHEN o.OrderDate >= '2024-01-01' THEN o.Quantity ELSE 0 END) AS sold_2024,
    SUM(CASE WHEN o.OrderDate >= '2025-01-01' THEN o.Quantity ELSE 0 END) AS sold_2025
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID
WHERE p.Category = 'Electronics'
GROUP BY p.ProductID, p.ProductName;

-- GOOD: FILTER clause — identical semantics, cleaner plan
SELECT
    p.ProductName,
    SUM(o.Quantity) FILTER (WHERE o.OrderDate >= '2024-01-01'
                              AND o.OrderDate <  '2025-01-01') AS sold_2024,
    SUM(o.Quantity) FILTER (WHERE o.OrderDate >= '2025-01-01'
                              AND o.OrderDate <  '2026-01-01') AS sold_2025
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID
WHERE p.Category = 'Electronics'
GROUP BY p.ProductID, p.ProductName;
```

---

### 3.5 Full optimized version of the provided query

Combining all recommendations:

```sql
-- Run once: indexes
CREATE INDEX IF NOT EXISTS idx_products_category_covering
    ON Products (Category, ProductID, ProductName);

CREATE INDEX IF NOT EXISTS idx_orders_product_quantity
    ON Orders (ProductID, Quantity);

ANALYZE Products;
ANALYZE Orders;

-- Optimized query
SELECT
    p.ProductID,
    p.ProductName,
    SUM(o.Quantity) AS TotalSold
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID   -- explicit join
WHERE p.Category = 'Electronics'                      -- SARGable, index-eligible
GROUP BY p.ProductID, p.ProductName                  -- integer PK grouping
ORDER BY TotalSold DESC
LIMIT 10;                                             -- Top-N heap sort
```

Expected plan after optimization:
```
Limit 10
  -> Sort (10 rows from the heap sort)
       -> HashAggregate (group by ProductID — integer hash)
            -> Hash Join
                 Hash Cond: (o.ProductID = p.ProductID)
                 -> Index Only Scan on idx_orders_product_quantity   (heap fetches: 0)
                 -> Index Only Scan on idx_products_category_covering
                        Index Cond: (Category = 'Electronics')       (heap fetches: 0)
```

Both table accesses become **Index-Only Scans** — zero heap blocks read.

---

## Summary

| Strategy | Technique | Benefit |
|---|---|---|
| **Indexing** | Index all FK child columns | Eliminates sequential scans on join columns |
| **Indexing** | Covering indexes | Enables Index-Only Scans (zero heap I/O) |
| **Indexing** | Partial indexes on constant filters | Smaller, faster indexes for high-frequency filters |
| **Indexing** | GIN + tsvector / trigram index | Makes full-text and substring searches index-driven |
| **Restructuring** | SARGable predicates | Ensures the planner can use indexes in `WHERE` |
| **Restructuring** | `JOIN` instead of correlated subquery | Reduces O(n²) subquery loops to a single pass |
| **Restructuring** | Explicit `INNER JOIN` syntax | Prevents accidental Cartesian products |
| **Restructuring** | `GROUP BY` integer PK | Faster hashing, eliminates duplicate-name ambiguity |
| **Restructuring** | `ORDER BY … LIMIT N` | Top-N heap sort instead of full O(n log n) sort |
| **Restructuring** | `IN(…)` over `OR` for equality lists | Enables BitmapOr index merge |
| **Aggregation** | Materialized views | Pre-computed results; sub-millisecond reads |
| **Aggregation** | Pre-aggregated summary tables + triggers | Real-time incremental aggregation; O(1) reads |
| **Aggregation** | Window functions (`RANK OVER PARTITION`) | Single-pass ranking without self-joins |
| **Aggregation** | `FILTER` clause over `CASE WHEN` | Cleaner conditional aggregation |
