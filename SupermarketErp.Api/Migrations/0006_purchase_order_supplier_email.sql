-- Placing a purchase order now e-mails it to the supplier (in the background, through the outbox).
-- These columns record each request and its outcome so the ERP can show "sent to x on ...", "not sent: reason"
-- or "sending...", and so a retried outbox event never sends the same request twice.
--   supplier_email_requested_at  when the order was placed or the e-mail was last re-sent (NULL: never requested)
--   supplier_emailed_at          when the last request was delivered to the mail server
--   supplier_email_to            the address it was sent to
--   supplier_email_error         why the last request was not sent (NULL when sent or still pending)
ALTER TABLE [procurement].[purchase_order] ADD
    supplier_email_requested_at DATETIMEOFFSET NULL,
    supplier_emailed_at DATETIMEOFFSET NULL,
    supplier_email_to VARCHAR(255) NULL,
    supplier_email_error VARCHAR(500) NULL;
