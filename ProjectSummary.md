# WarehouseX – Project Summary

## Project Overview

WarehouseX is a logistics company whose order processing service suffered from slow
database queries, inefficient application code, and unstable runtime behaviour.
This project applied a structured five-stage optimization and debugging workflow,
assisted by GitHub Copilot at every stage.

---

## Deliverables

### 1. Strategic Plan Document
**File:** [`1_StrategicPlanDocument.md`](1_StrategicPlanDocument.md)

A document outlining the planned optimizations before any code was written or changed.
Covers three core strategies — indexing, explicit JOIN rewriting, and SARGable query
restructuring — applied across the full WarehouseX schema. Includes 10 identified
anti-patterns with rationale, the exact SQL to apply each fix, and expected performance
impact per change.

**Supporting document:** [`Optimizations.md`](Optimizations.md)  — post-implementation
conclusions with measured speedup figures (up to 52× improvement).

---

### 2. Revised SQL Query
**File:** [`2_RevisedSQLQuery.md`](2_RevisedSQLQuery.md) — see the *Optimized Query* section

A single optimized query that consolidates all performance improvements identified
in the analysis of the original query:

```sql
SELECT
    p.ProductID,
    p.ProductName,
    SUM(COALESCE(o.Quantity, 0)) AS TotalSold
FROM Orders o
INNER JOIN Products p ON p.ProductID = o.ProductID
WHERE p.Category = 'Electronics'
GROUP BY p.ProductID, p.ProductName
ORDER BY TotalSold DESC
LIMIT 10;
```

Eight inefficiencies were resolved: missing category and FK indexes, `GROUP BY VARCHAR`
correctness risk, full sort without `LIMIT`, absent covering indexes, and silent `NULL`
handling in `SUM`.

**Supporting files:** [`04_optimizations.sql`](04_optimizations.sql) (index DDL), [`05_execution_plan_comparison.sql`](05_execution_plan_comparison.sql) (EXPLAIN output).

---

### 3. Optimized Application Code
**File:** [`3_OptimizedApplicationCode.md`](3_OptimizedApplicationCode.md)  
**Implementation:** [`07_AppOptimized.cs`](07_AppOptimized.cs)

The updated and refined application logic addressing 13 performance anti-patterns across
three categories:

| Category | Anti-patterns fixed | Key technique |
|---|---|---|
| A – Inefficient loops | 4 | Batch SQL, `StringBuilder`, single transaction |
| B – Redundant DB calls | 4 | JOIN queries, `IN (…)` batching, shared connection |
| C – Unoptimized I/O | 5 | `StreamWriter`, single JSONL archive, streaming writes |

**Supporting files:** [`06_AppUnoptimized.cs`](06_AppUnoptimized.cs) (baseline), [`AnalizeProvidedLoop.md`](AnalizeProvidedLoop.md) (N+1 loop deep-dive).

---

### 4. Debugged Code
**File:** [`4_DebuggedCode.md`](4_DebuggedCode.md)  
**Implementation:** [`08_AppStable.cs`](08_AppStable.cs)

The final, corrected version of the application code addressing all runtime errors and
stability issues across three categories:

| Category | Issues fixed |
|---|---|
| S-1 Null reference exceptions | 6 — parameter guards, nullable DB columns, null-forgiving operator replaced |
| S-2 Uncaught exceptions | 17 — all DB and file-I/O operations wrapped with contextual `try/catch` |
| S-3 Edge cases | 8 — empty lists, invalid discount/quantity ranges, missing records |

**Supporting files:**  
[`DebugTheProvidedCode.md`](DebugTheProvidedCode.md) — `ProcessOrder` resilience analysis  
[`DebuggingSuggestions.md`](DebuggingSuggestions.md) — null check & validation efficiency

---

### 5. Reflective Summary
**File:** [`5_ReflectiveSummary.md`](5_ReflectiveSummary.md)

A structured explanation of how GitHub Copilot assisted at each of the four development
stages:

| Stage | Copilot role | Primary value |
|---|---|---|
| Strategic plan | Architecture analyst + DBA advisor | Identified 10 anti-patterns with speedup estimates in one session |
| SQL query | Query reviewer + correctness checker | Caught 8 issues including a silent `GROUP BY` correctness bug |
| Code optimization | Refactoring partner + benchmark author | Produced 13 labelled fixes with quantified improvement estimates |
| Debugging | Fault-injection tester + resilience reviewer | Found silent failures that happy-path testing misses |

---

## File Index

| # | File | Type | Role |
|---|---|---|---|
| — | [`01_schema.sql`](01_schema.sql) | SQL | Database schema |
| — | [`02_sample_data.sql`](02_sample_data.sql) | SQL | Seed data |
| — | [`03_unoptimized_queries.sql`](03_unoptimized_queries.sql) | SQL | Baseline queries |
| — | [`04_optimizations.sql`](04_optimizations.sql) | SQL | Index DDL + optimized queries |
| — | [`05_execution_plan_comparison.sql`](05_execution_plan_comparison.sql) | SQL | EXPLAIN before/after |
| — | [`06_AppUnoptimized.cs`](06_AppUnoptimized.cs) | C# | Baseline application code |
| 3 | [`07_AppOptimized.cs`](07_AppOptimized.cs) | C# | Performance-optimized code |
| 4 | [`08_AppStable.cs`](08_AppStable.cs) | C# | Stability & resilience hardened code |
| 1 | [`1_StrategicPlanDocument.md`](1_StrategicPlanDocument.md) | Doc | Strategic plan |
| 2 | [`2_RevisedSQLQuery.md`](2_RevisedSQLQuery.md) | Doc | Revised SQL query analysis |
| 3 | [`3_OptimizedApplicationCode.md`](3_OptimizedApplicationCode.md) | Doc | Optimized code review |
| 3 | [`AnalizeProvidedLoop.md`](AnalizeProvidedLoop.md) | Doc | Loop optimization deep-dive |
| 3 | [`Optimizations.md`](Optimizations.md) | Doc | Optimization conclusions |
| 4 | [`4_DebuggedCode.md`](4_DebuggedCode.md) | Doc | Stability scenario review |
| 4 | [`DebugTheProvidedCode.md`](DebugTheProvidedCode.md) | Doc | ProcessOrder debug report |
| 4 | [`DebuggingSuggestions.md`](DebuggingSuggestions.md) | Doc | Validation efficiency review |
| 5 | [`5_ReflectiveSummary.md`](5_ReflectiveSummary.md) | Doc | Reflective summary |
