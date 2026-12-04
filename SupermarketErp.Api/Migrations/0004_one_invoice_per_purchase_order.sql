-- A goods receipt (purchase order) is invoiced once. The API checks it before saving; this index makes the rule
-- hold when two people record an invoice for the same order at the same moment. Invoices without an order
-- (expenses) and cancelled invoices are not counted, so a cancelled invoice can be replaced.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ux_supplier_invoice_purchase_order'
               AND object_id = OBJECT_ID(N'[finance].[supplier_invoice]'))
    EXEC(N'CREATE UNIQUE INDEX ux_supplier_invoice_purchase_order
           ON [finance].[supplier_invoice](purchase_order_id)
           WHERE purchase_order_id IS NOT NULL AND status IN (''OPEN'', ''PARTIALLY_PAID'', ''PAID'')');
