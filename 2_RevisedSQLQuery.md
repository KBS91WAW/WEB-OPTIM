# 2. Revised SQL Query – WarehouseX Inefficiency Analysis & Optimized Query

## Query Under Review

```sql
SELECT p.ProductName, SUM(o.Quantity) AS TotalSold
FROM Orders o
JOIN Products p ON o.ProductID = p.ProductID
WHERE p.Category = 'Electronics'
GROUP BY p.ProductName
ORDER BY TotalSold DESC;
```

---

## Detected Inefficiencies

### 1. No index on `Products.Category` (filter column)

**Severity: High**

The `WHERE p.Category = 'Electronics'` clause filters the `Products` table on `Category`. Without an index on this column, the database performs a full sequential scan of the entire `Products` table and discards all rows that do not match — even if only a small fraction belong to the `'Electronics'` category.

**Impact:** Every execution of this query reads the full `Products` table regardless of how selective the category filter is.

**Fix:**
```sql
CREATE INDEX idx_products_category ON Products (Category);
```

---

### 2. No index on `Orders.ProductID` (FK join column)

**Severity: High**

The `JOIN Products p ON o.ProductID = p.ProductID` condition requires efficient lookup of order rows by product. Without an index on `Orders.ProductID`, the database must perform a full sequential scan of the `Orders` table for every product match, turning an O(log n) operation into O(n).

This is the most common missed index in relational schemas — primary keys are indexed automatically, but foreign key columns on the child (referencing) side are not.

**Impact:** As the `Orders` table grows, join performance degrades linearly.

**Fix:**
```sql
CREATE INDEX idx_orders_product_id ON Orders (ProductID);
```

---

### 3. `GROUP BY` on a `VARCHAR` column instead of an integer key

**Severity: Medium**

```sql
GROUP BY p.ProductName
```

Grouping by `ProductName` (a variable-length string) is slower than grouping by `ProductID` (an integer) for two reasons:

- **Hashing/comparison cost:** String comparison and hashing is significantly more expensive than integer operations, especially for long product names.
- **Correctness risk:** If two distinct products share the same name (e.g., a rebranded SKU), they will be incorrectly merged into a single group, producing wrong `TotalSold` figures.

**Fix:** Group by the integer primary key and include `ProductName` in the select list:
```sql
SELECT p.ProductID, p.ProductName, SUM(o.Quantity) AS TotalSold
FROM Orders o
JOIN Products p ON o.ProductID = p.ProductID
WHERE p.Category = 'Electronics'
GROUP BY p.ProductID, p.ProductName
ORDER BY TotalSold DESC;
```

---

### 4. `ORDER BY` without `LIMIT` forces a full sort

**Severity: Medium**

```sql
ORDER BY TotalSold DESC
```

Without a `LIMIT` clause, the database must fully sort every group in the result set before returning any rows. This is an expensive operation — O(n log n) — on potentially thousands of product groups. If the business purpose is a dashboard or report showing top sellers, only the top N rows are actually used.

**Fix (if only top results are needed):**
```sql
ORDER BY TotalSold DESC
LIMIT 10;
```
With `LIMIT`, the planner can switch from a full sort to a cheaper **Top-N heap sort**, which only tracks the N largest values.

---

### 5. No covering index — heap access required for every matching product row

**Severity: Medium**

Even after adding `idx_products_category`, the planner must follow each index entry back to the heap to retrieve `ProductID` and `ProductName`. A **covering index** that includes all three columns eliminates this heap lookup entirely, enabling an **Index-Only Scan**.

**Fix:**
```sql
CREATE INDEX idx_products_category_covering
    ON Products (Category, ProductID, ProductName);
```
With this index, the `Products` side of the query is resolved entirely from index pages — no heap blocks are read.

---

### 6. No covering index on `Orders` for the aggregation

**Severity: Low–Medium**

The aggregation `SUM(o.Quantity)` reads `Quantity` from the `Orders` heap for every matching row. A covering index on `(ProductID, Quantity)` allows the database to compute the sum directly from the index without touching the main table.

**Fix:**
```sql
CREATE INDEX idx_orders_product_quantity
    ON Orders (ProductID, Quantity);
```

---

### 7. Join order may not be optimal without statistics guidance

**Severity: Low**

The query starts from `Orders` and joins to `Products`. If the `'Electronics'` category is highly selective (e.g., only 2% of products), it would be cheaper to scan `Products` first (using the category index), obtain the small set of matching `ProductID` values, and then look up only those rows in `Orders`. Most modern planners will detect this from table statistics, but only if `ANALYZE` has been run recently and the indexes exist to make the alternative plan viable.

**Fix:** Ensure table statistics are up to date:
```sql
ANALYZE Products;
ANALYZE Orders;
```

---

### 8. `SUM(o.Quantity)` is silent about `NULL` values

**Severity: Low (correctness)**

`SUM` ignores `NULL` values without raising an error. If `Quantity` is nullable and some rows have `NULL` due to data entry errors, those rows are silently excluded from the total, producing understated sales figures with no warning.

**Fix:** Add a `NOT NULL` constraint at the schema level, or make the problem explicit in the query:
```sql
SUM(COALESCE(o.Quantity, 0)) AS TotalSold
```

---

## Optimized Query

Applying all fixes above:

```sql
-- Indexes (run once)
CREATE INDEX IF NOT EXISTS idx_products_category_covering
    ON Products (Category, ProductID, ProductName);

CREATE INDEX IF NOT EXISTS idx_orders_product_quantity
    ON Orders (ProductID, Quantity);

ANALYZE Products;
ANALYZE Orders;

-- Rewritten query
SELECT
    p.ProductID,
    p.ProductName,
    SUM(o.Quantity) AS TotalSold
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID   -- explicit join syntax
WHERE p.Category = 'Electronics'
GROUP BY p.ProductID, p.ProductName                  -- group by integer PK, not VARCHAR
ORDER BY TotalSold DESC
LIMIT 10;                                             -- remove if full result is required
```

---

## Summary of Findings

| # | Issue | Severity | Fix |
|---|---|---|---|
| 1 | No index on `Products.Category` | High | `CREATE INDEX idx_products_category` |
| 2 | No index on `Orders.ProductID` (FK) | High | `CREATE INDEX idx_orders_product_id` |
| 3 | `GROUP BY VARCHAR` instead of integer PK | Medium | `GROUP BY p.ProductID, p.ProductName` |
| 4 | `ORDER BY` without `LIMIT` — full sort | Medium | Add `LIMIT N` if top-N is the goal |
| 5 | No covering index on `Products` | Medium | Include `ProductID, ProductName` in category index |
| 6 | No covering index on `Orders` | Low–Medium | `CREATE INDEX … ON Orders (ProductID, Quantity)` |
| 7 | Join order may be suboptimal | Low | Run `ANALYZE` to keep planner statistics fresh |
| 8 | `SUM` silently ignores `NULL` Quantity | Low | Add `NOT NULL` constraint or use `COALESCE` |
