-- =============================================================================
-- WarehouseX Logistics Database Schema
-- Initial schema WITHOUT any indexes (baseline for optimization demonstration)
-- Compatible with: PostgreSQL 14+
-- =============================================================================

-- Drop existing tables if re-running this script
DROP TABLE IF EXISTS inventory      CASCADE;
DROP TABLE IF EXISTS order_items    CASCADE;
DROP TABLE IF EXISTS orders         CASCADE;
DROP TABLE IF EXISTS products       CASCADE;
DROP TABLE IF EXISTS customers      CASCADE;
DROP TABLE IF EXISTS suppliers      CASCADE;
DROP TABLE IF EXISTS warehouses     CASCADE;

-- ---------------------------------------------------------------------------
-- SUPPLIERS
-- ---------------------------------------------------------------------------
CREATE TABLE suppliers (
    supplier_id   SERIAL        PRIMARY KEY,
    name          VARCHAR(150)  NOT NULL,
    contact_email VARCHAR(200),
    phone         VARCHAR(30),
    country       VARCHAR(80),
    lead_time_days INT          DEFAULT 7,
    created_at    TIMESTAMP     DEFAULT NOW()
);

-- ---------------------------------------------------------------------------
-- WAREHOUSES
-- ---------------------------------------------------------------------------
CREATE TABLE warehouses (
    warehouse_id SERIAL       PRIMARY KEY,
    name         VARCHAR(100) NOT NULL,
    location     VARCHAR(200),
    capacity     INT          NOT NULL,
    created_at   TIMESTAMP    DEFAULT NOW()
);

-- ---------------------------------------------------------------------------
-- PRODUCTS
-- ---------------------------------------------------------------------------
CREATE TABLE products (
    product_id   SERIAL         PRIMARY KEY,
    name         VARCHAR(200)   NOT NULL,
    category     VARCHAR(100),
    price        NUMERIC(10,2)  NOT NULL CHECK (price >= 0),
    stock_qty    INT            NOT NULL DEFAULT 0,
    supplier_id  INT            REFERENCES suppliers(supplier_id),
    sku          VARCHAR(50)    UNIQUE,
    created_at   TIMESTAMP      DEFAULT NOW()
    -- NOTE: No index on category, supplier_id, or created_at intentionally
    --       to demonstrate unoptimized query performance.
);

-- ---------------------------------------------------------------------------
-- CUSTOMERS
-- ---------------------------------------------------------------------------
CREATE TABLE customers (
    customer_id SERIAL        PRIMARY KEY,
    first_name  VARCHAR(80)   NOT NULL,
    last_name   VARCHAR(80)   NOT NULL,
    email       VARCHAR(200)  UNIQUE,
    phone       VARCHAR(30),
    city        VARCHAR(100),
    country     VARCHAR(80),
    created_at  TIMESTAMP     DEFAULT NOW()
    -- NOTE: No index on email, city, country, or created_at intentionally.
);

-- ---------------------------------------------------------------------------
-- ORDERS
-- ---------------------------------------------------------------------------
CREATE TABLE orders (
    order_id         SERIAL         PRIMARY KEY,
    customer_id      INT            REFERENCES customers(customer_id),
    order_date       DATE           NOT NULL DEFAULT CURRENT_DATE,
    status           VARCHAR(30)    NOT NULL DEFAULT 'PENDING',
        -- Possible values: PENDING, PROCESSING, SHIPPED, DELIVERED, CANCELLED
    total_amount     NUMERIC(12,2)  DEFAULT 0,
    shipping_address TEXT,
    created_at       TIMESTAMP      DEFAULT NOW()
    -- NOTE: No index on customer_id, order_date, or status intentionally.
    --       These are the most-queried columns and absence of indexes causes
    --       full sequential scans on a potentially millions-of-rows table.
);

-- ---------------------------------------------------------------------------
-- ORDER ITEMS  (many-to-many bridge between orders and products)
-- ---------------------------------------------------------------------------
CREATE TABLE order_items (
    item_id    SERIAL         PRIMARY KEY,
    order_id   INT            REFERENCES orders(order_id),
    product_id INT            REFERENCES products(product_id),
    quantity   INT            NOT NULL CHECK (quantity > 0),
    unit_price NUMERIC(10,2)  NOT NULL,
    created_at TIMESTAMP      DEFAULT NOW()
    -- NOTE: No composite index on (order_id, product_id) intentionally.
    --       Joins between orders and order_items will be very slow without this.
);

-- ---------------------------------------------------------------------------
-- INVENTORY  (product stock per warehouse)
-- ---------------------------------------------------------------------------
CREATE TABLE inventory (
    inventory_id SERIAL      PRIMARY KEY,
    product_id   INT         REFERENCES products(product_id),
    warehouse_id INT         REFERENCES warehouses(warehouse_id),
    quantity     INT         NOT NULL DEFAULT 0,
    last_updated TIMESTAMP   DEFAULT NOW(),
    UNIQUE (product_id, warehouse_id)
    -- NOTE: No index on warehouse_id or last_updated individually,
    --       beyond the implicit UNIQUE index.
);
