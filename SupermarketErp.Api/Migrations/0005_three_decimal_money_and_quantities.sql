-- The Tunisian dinar has three decimals (millimes) and weights are kept to the gram (three decimals of a kilogram),
-- but these columns, inherited from the original schema, kept only two: SQL Server silently rounded every value
-- (a price of 1.655 TND became 1.660, a 0.755 kg sale became 0.760 kg, a 0.0005 kg receipt became an empty lot).
-- Widen them to three decimals, like the finance and online-order columns. Existing values are kept as they are;
-- widening the scale never changes a stored value.
ALTER TABLE [inventory].[lot_entry] ALTER COLUMN on_hand_value DECIMAL(19,3) NULL;
ALTER TABLE [inventory].[lot_entry] ALTER COLUMN reserved_value DECIMAL(19,3) NULL;

ALTER TABLE [pricing].[product_price] ALTER COLUMN unit_price DECIMAL(19,3) NULL;

ALTER TABLE [procurement].[purchase_order_line] ALTER COLUMN value DECIMAL(19,3) NULL;
ALTER TABLE [procurement].[purchase_order_line] ALTER COLUMN unit_cost DECIMAL(19,3) NULL;

ALTER TABLE [pos].[transaction_line] ALTER COLUMN value DECIMAL(19,3) NULL;
ALTER TABLE [pos].[transaction_line] ALTER COLUMN line_total DECIMAL(19,3) NULL;

ALTER TABLE [pos].[cash_session] ALTER COLUMN opening_float DECIMAL(19,3) NULL;
ALTER TABLE [pos].[cash_session] ALTER COLUMN expected_cash DECIMAL(19,3) NULL;
ALTER TABLE [pos].[cash_session] ALTER COLUMN counted_cash DECIMAL(19,3) NULL;

-- Legacy ledger rows are only read, but keep them consistent with the journal.
ALTER TABLE [finance].[ledger_entry] ALTER COLUMN amount DECIMAL(19,3) NULL;
