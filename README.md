# Supermarket ERP API

**Frontends**

- ERP back office: https://github.com/Maher-Khemakhem/ERP_frontend
- Customer storefront: https://github.com/Maher-Khemakhem/storefront

The Supermarket ERP API is the backend for a supermarket operations platform. It provides the shared services used by the staff ERP application and the customer storefront, keeping products, stock, sales, purchasing, finance, and online orders in one system.

## What the API does

- Manages products, inventory, prices, and promotions.
- Supports in-store sales, tills, and cash sessions.
- Tracks suppliers, purchase orders, goods receiving, invoices, and financial records.
- Provides a customer catalog, shopping carts, and online orders.
- Integrates with Stripe test checkout for online payments.
- Protects staff and customer actions with JWT authentication and role-based permissions.

The backend is a .NET 10 ASP.NET Core modular monolith: one API process organized into feature areas such as Auth, Inventory, POS, Procurement, Finance, and Ecommerce. SQL Server stores application data. Background workers process financial events and expire unpaid online orders.

## Connected applications

Two separate web applications use this API. They share one database, one login system, and one stock count.

```mermaid
flowchart LR
    Staff["ERP back office<br/>(ERP_frontend, :5173)"] -->|"/api, /uploads"| Api["Supermarket ERP API<br/>:8080"]
    Shop["Customer storefront<br/>(storefront, :5174)"] -->|"/api/store, /uploads"| Api
    Api --> Db[(SQL Server)]
    Shop -->|redirect to pay| Stripe[Stripe test checkout]
    Stripe -->|"webhook /api/store/stripe/webhook"| Api
```

| Application | Repository | Users | Dev server |
|---|---|---|---|
| ERP back office | [ERP_frontend](https://github.com/Maher-Khemakhem/ERP_frontend) | Staff roles | `https://localhost:5173` |
| Customer storefront | [storefront](https://github.com/Maher-Khemakhem/storefront) | Customers | `http://localhost:5174` |

**Development.** Both Vite dev servers proxy `/api` and `/uploads` to `http://localhost:8080`, so the frontends need no API URL setting and CORS is not involved. In the Development environment the API also accepts browser requests from any `localhost`, loopback, or private-network origin that uses a non-default port, so a frontend can call the API directly or from another device on your network.

**Production.** Browsers can only call the API from origins listed in `CORS_ALLOWED_ORIGINS`. List both applications, comma separated:

```text
CORS_ALLOWED_ORIGINS=https://erp.example.com,https://shop.example.com
```

If a frontend is not served from the same host as the API, build it with `VITE_API_BASE_URL` set to the API address (the ERP back office reads this setting). Set `STRIPE_STOREFRONT_RETURN_BASE_URL` to the storefront checkout page so customers return to the right place after paying.

## Run locally

### Requirements

- .NET 10 SDK
- Docker Desktop
- A SQL Server client such as SQL Server Management Studio or Azure Data Studio

From the repository root, start the local SQL Server container and Mailpit (a local mail catcher):

```powershell
$env:MSSQL_SA_PASSWORD = "Choose-a-strong-local-password-123!"
docker compose -f docker-compose.sqlserver.yml up -d
```

Connect to `localhost,1433` as `sa` with that password and create the application database if it does not already exist:

```sql
CREATE DATABASE supermarket_erp_saas_dev;
```

Create the API's local environment file:

```powershell
Copy-Item backend-.net/SupermarketErp.Api/.env.example backend-.net/SupermarketErp.Api/.env
```

Edit `.env` and set `JWT_SECRET` to at least 32 random characters. Set `DB_PASSWORD` to the same password used for the SQL Server container. The `.env` file is ignored by Git; do not commit secrets.

The example `.env` sends e-mail to Mailpit (`SMTP_HOST=localhost`, `SMTP_PORT=1025`). Open [http://localhost:8025](http://localhost:8025) to see the messages the API sends, such as purchase orders e-mailed to suppliers. Nothing is delivered to real addresses. Leave `SMTP_HOST` empty to turn e-mail off; orders are still placed and show that the e-mail was not sent.

Run the API from the repository root:

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project backend-.net/SupermarketErp.Api
```

If Windows blocks the generated application executable, run it through the .NET host:

```powershell
dotnet run --project backend-.net/SupermarketErp.Api -p:UseAppHost=false
```

The API listens on `http://localhost:8080`.

- Interactive API explorer: [http://localhost:8080/swagger](http://localhost:8080/swagger) (Development only)
- OpenAPI document: [http://localhost:8080/openapi/v1.json](http://localhost:8080/openapi/v1.json) (Development only)
- Liveness check: [http://localhost:8080/health/live](http://localhost:8080/health/live)
- Database readiness check: [http://localhost:8080/health/ready](http://localhost:8080/health/ready)

On a fresh database, create the first administrator with `POST /api/auth/register` before allowing customer registration. Protected endpoints require a bearer token; the registration and login responses include one.

## Database changes

The API applies pending SQL migrations at startup and records them in `platform.schema_migrations`. The initial schema is in `SupermarketErp.Api/Migrations/0001_initial.sql`. Add a new numbered file for each future schema change, such as `0002_add_product_barcode.sql`; do not edit a migration already applied to a shared database. Migration scripts run as a single SQL Server batch inside a transaction, so do not use `GO` separators. See [the migration guide](SupermarketErp.Api/Migrations/README.md).

## Roles and permissions

Every endpoint requires a valid bearer token unless it is listed as public below. Tokens carry the user's roles, and the API checks them on every request. The frontends hide screens a user cannot use, but that is only a convenience: the API is the security boundary.

There are five staff roles and one customer role: `ADMIN`, `MANAGER`, `CASHIER`, `INVENTORY_MANAGER`, `ACCOUNTANT`, and `CUSTOMER`.

| Area | Read | Change |
|---|---|---|
| Users and roles (`/api/auth/...`) | `ADMIN` | `ADMIN` |
| Products, stock, prices, promotions | All staff roles | `ADMIN`, `MANAGER`, `INVENTORY_MANAGER` |
| Suppliers and low-stock alerts | All staff roles | `ADMIN`, `MANAGER`, `INVENTORY_MANAGER` |
| Purchase orders and receiving | `ADMIN`, `MANAGER`, `INVENTORY_MANAGER`, `ACCOUNTANT` | `ADMIN`, `MANAGER`, `INVENTORY_MANAGER` |
| Point of sale (tills, sessions, tickets) | All staff roles | `ADMIN`, `MANAGER`, `CASHIER` |
| Online orders (staff view and fulfillment) | `ADMIN`, `MANAGER`, `CASHIER` | `ADMIN`, `MANAGER`, `CASHIER` |
| Finance (journals, invoices, payments, reports) | `ADMIN`, `MANAGER`, `ACCOUNTANT` | `ADMIN`, `MANAGER`, `ACCOUNTANT` |
| Invoice status of each purchase order (`/api/finance/purchase-order-billing`) | `ADMIN`, `MANAGER`, `INVENTORY_MANAGER`, `ACCOUNTANT` | — |
| Customer cart, orders, and Stripe checkout (`/api/store/...`) | `CUSTOMER` | `CUSTOMER` |

Accountants can read purchase orders so they can match supplier invoices to goods receipts, but they cannot change them.

**Matching supplier invoices to receipts.** The API refuses an invoice whose supplier does not exist, or whose purchase order is unknown, belongs to another supplier, is not received yet, or already has an invoice (a database index enforces the last rule too). A linked invoice clears exactly the value booked to "goods received not invoiced" at receipt; any difference goes to `PURCHASE_PRICE_VARIANCE`. An invoice without a purchase order (electricity, services) is booked to `PURCHASE_EXPENSES`. Both count in the profit-and-loss report.

**Public endpoints** (no token):

- `GET /api/auth/setup-status`, `POST /api/auth/register`, and `POST /api/auth/login` for staff. Registration only creates the first administrator on an empty database; after that, an `ADMIN` creates staff accounts.
- `POST /api/store/auth/register` and `POST /api/store/auth/login` for customers.
- `GET /api/store/products/...`, the customer product catalog.
- `GET /uploads/products/{filename}`, product images.
- `POST /api/store/stripe/webhook`, called by Stripe.
- The phone scanner endpoints under `/api/pos/scanner-sessions/{sessionId}`. A scanner pairing is limited to one in-progress ticket and is lost when the API restarts.
- `GET /health/live` and `GET /health/ready`.

## Architecture

Each feature area under `SupermarketErp.Api/Features/` is a module with the same four layers:

| Layer | Holds | May depend on |
|---|---|---|
| `Domain` | Entities that enforce their own rules (a ticket completes once, a journal entry must balance). Plain C#. | Nothing else |
| `Application` | Services that run one use case in one transaction, and the interfaces they need. | Its own domain, `IUnitOfWork`, `IEventOutbox`, and the public contracts of other modules |
| `Infrastructure` | Repositories. They load and store entities and contain no business rules. | EF Core |
| `Presentation` | Controllers and endpoints. They call application services only. | Application |

How the pieces work together:

- **One database, clear boundaries.** All modules share one `BusinessDbContext` so a sale can commit POS and stock changes atomically. A module touches only its own tables and calls other modules through their contracts (`IInventoryStock`, `IPricingCalculator`, `IAuthService`). Architecture tests enforce this.
- **Transactions.** Application services run inside `IUnitOfWork.InTransaction`, which saves and commits once. If SQL Server picks the transaction as a deadlock victim, the whole unit of work is run again (up to 4 attempts). Hot rows (a product's stock level, a cash session) are loaded with an update lock so concurrent sales queue up instead of deadlocking.
- **Events.** A service publishes an event with `IEventOutbox.Publish`; it is stored in `platform.dotnet_outbox` in the same transaction as the business change. `OutboxProcessor` delivers events at least once, in order, to the `IOutboxHandler` that the owning module registered (for example, Finance books sales and receipts, Procurement raises low-stock alerts). Failed events are retried with backoff and dead-lettered after 5 attempts, so handlers must be idempotent.
- **Errors.** Business failures throw `DomainValidationException` (HTTP 400) or `ConflictException` (HTTP 409). Anything else is a bug and returns 500 with the error logged. Unique and foreign key violations return 409.

### Modules and who may call whom

```mermaid
flowchart LR
    Pos --> Inventory
    Pos --> Pricing
    Ecommerce --> Inventory
    Ecommerce --> Pricing
    Pricing --> Inventory
    Procurement --> Inventory
    Inventory --> Auth
    Pricing --> Auth
    Pos --> Auth
    Ecommerce --> Auth
    Procurement --> Auth
    Finance --> Auth
```

An arrow means "may call the public contract of". There are no cycles, and Finance and Procurement never call POS or each other: they learn about sales and receipts only through events. The architecture tests fail the build if a module breaks these rules.

### How a request flows

```mermaid
flowchart LR
    Client -->|HTTP| Controller
    Controller --> Service["Application service"]
    Service --> Entity["Domain entity (rules)"]
    Service --> Repo["Repository"]
    Service --> UoW["IUnitOfWork (one transaction)"]
    Service --> Outbox["IEventOutbox"]
    Repo --> DB[(SQL Server)]
    UoW --> DB
    Outbox --> DB
```

### Example: a cash sale

```mermaid
sequenceDiagram
    participant Till as Till (HTTP)
    participant Pos as PosService
    participant Inv as IInventoryStock
    participant Db as SQL Server
    participant Out as OutboxProcessor
    participant Fin as Finance handler

    Till->>Pos: complete ticket (cash)
    Pos->>Db: begin transaction, lock the cash session
    Pos->>Inv: sell each line (first expired, first out)
    Inv->>Db: lock stock, deduct lots
    Pos->>Db: ticket completed, drawer updated, SaleCompleted event stored
    Pos->>Db: commit (all or nothing)
    Pos-->>Till: 200 OK
    Out->>Db: pick up the event
    Out->>Fin: handle SaleCompleted
    Fin->>Db: book a balanced journal entry, once per event key
```

The sale and its event commit together, so a failure never leaves stock deducted without a ticket, or a ticket without its event. The books are updated a moment later by the handler; if it fails, the event is retried.

### Shared pieces

| Piece | Location | Role |
|---|---|---|
| `IUnitOfWork`, `IEventOutbox`, `OutboxProcessor`, `IOutboxHandler` | `Infrastructure/` | Transactions, deadlock retry, and event delivery. They know nothing about module tables. |
| `DomainValidationException`, `ConflictException` | `Shared/` | The only exceptions that become 400 and 409 responses. |
| `ApiExceptionMiddleware` | `Infrastructure/` | Turns exceptions into the standard error response. |
| Architecture tests | `SupermarketErp.Api.Tests/ModuleBoundaryTests.cs` | Enforce module dependencies, layer rules, exception use, and one handler per event. |

### Known gaps

- `StripeCheckout`, `AuthService`, `InventoryStock` and `PricingService` still use the database context directly. A test stops this list from growing.
- Stock rules (first-expired-first-out) live in `InventoryStock`, not in a stock aggregate.
- Phone scanner pairings are kept in memory and are lost on restart.

## Tests

The integration tests start the real API against a throwaway SQL Server database (`supermarket_erp_test_<guid>`, created and dropped by each test class), so SQL Server must be running. They use the server from `TEST_DB_CONNECTION_STRING` if set, otherwise the `DB_*` settings in `SupermarketErp.Api/.env`.

```powershell
dotnet test backend-.net/SupermarketErp.Api.Tests
```

They cover the main flows (sales, receipts, online orders, finance, the outbox), concurrent sales, and the architecture rules above. Tests run one at a time because they set process-wide environment variables.

If Windows application control blocks the freshly built test or API DLL (`FileLoadException ... 0x800711C7`), change any string in the code and rebuild.

## Configuration

The API reads settings from environment variables or the local `.env` file. See [`SupermarketErp.Api/.env.example`](SupermarketErp.Api/.env.example) for the full template.

| Setting | Required | Purpose |
|---|---:|---|
| `JWT_SECRET` | Yes | Signs authentication tokens; must be at least 32 bytes. |
| `DB_CONNECTION_STRING` | No | Complete SQL Server connection string; takes precedence over the individual database settings. |
| `DB_HOST`, `DB_PORT`, `DB_NAME` | No | SQL Server address and database name. |
| `DB_USERNAME`, `DB_PASSWORD` | No | SQL Server credentials. |
| `APP_UPLOAD_DIR` | No | Persistent directory for product images. |
| `CORS_ALLOWED_ORIGINS` | In production | Comma-separated browser origins allowed to call the API (for example `https://erp.example.com`). Development allows local origins automatically; elsewhere, unlisted origins are blocked. |
| `STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET`, `STRIPE_TND_TO_EUR_RATE` | No | Stripe test checkout settings. |
| `STRIPE_STOREFRONT_RETURN_BASE_URL` | No | Storefront URL used after checkout. |

## Build

From the repository root:

```powershell
dotnet build backend-.net/SupermarketErp.Api/SupermarketErp.Api.csproj
```
