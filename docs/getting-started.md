# Getting started

The [README](../README.md) gets the system running (Quick start), signs in as the seeded administrator and lists the commands. This guide starts from there with an access token in hand: three requests worth watching, and what to check when something goes wrong.

# 3. Create the database and apply every module's migrations
make ef-update-all

# 4. Build and start the API
docker compose up --build host
```

What each step does:

1. The compose file joins every container to an external network so other compose files (the split deployment, the load test) can reach the same infrastructure by host name.
2. PostgreSQL, RabbitMQ and Redis start with development credentials. Keycloak starts in `start-dev` mode and imports `keycloak/realm-modular-monolith.json` the first time. Keycloak keeps its state under `.containers/mm.keycloak`. After editing the realm file, delete that folder to import again.
3. The application never migrates the database itself (see [Database changes](../README.md#database-changes)). `make ef-update-all` is the local-development shortcut: it creates `modular-monolith-db` if missing and applies the migrations of every module that has a database (IAM has none). The Hangfire storage schema is created by Hangfire when the API starts.
4. The `host` service builds `src/Host/Host/Dockerfile` and listens on `http://localhost:5001`. If you skip step 3 the container exits at startup with a message naming the module and the pending migrations.

### Run everything with .NET Aspire instead

`src/Host/AppHost` is a .NET Aspire AppHost that performs the four steps above in one command. It needs only the .NET 10 SDK and a running Docker: no Docker network, no Make, no global `dotnet-ef` (it comes from the local tool manifest `.config/dotnet-tools.json`).

```bash
dotnet run --project src/Host/AppHost
```

Or set `AppHost` as the startup project in Visual Studio or Rider. The AppHost then:

1. Starts PostgreSQL, RabbitMQ (with the management plugin) and Keycloak (realm imported from `keycloak/`), with the same ports and credentials as `docker-compose.yml`. Their data lives in Docker volumes; to import an edited realm again, delete the Keycloak data volume.
2. Runs `dotnet tool restore`, then `dotnet ef database update` for Outbox, Notifications, Products and Inventory, one after another, like `make ef-update-all`. Each step is a resource in the dashboard with its own console log.
3. Starts the API on `http://localhost:5001` once every migration has finished, and points its OpenTelemetry export at the Aspire dashboard.

The Aspire dashboard opens on `http://localhost:18888` and replaces the `mm.aspire-dashboard` container. The links in the table below stay the same. The API's traces and metrics appear under the telemetry source `modular-monolith-<machine name>`, because the API sets its own service name and instance id. Stop the Docker Compose stack first: both use the same host ports.

The AppHost uses Aspire 17. Its dashboard and orchestrator come from the Aspire CLI bundle, which the build finds on its own: an installed `aspire` CLI, otherwise it fetches one through `dnx` the first time.

Settings in `src/Host/AppHost/appsettings.json` (or `dotnet run --project src/Host/AppHost -- --AppHost:Name=value`):

| Setting | Default | Effect |
| :-- | :-- | :-- |
| `AppHost:UseRedis` | `false` | `true` also starts Redis and switches the cache and the SignalR backplane to it. Off by default, as in `docker-compose.yml`. |
| `AppHost:KeycloakImageTag` | `26.7` | The Keycloak image tag. `latest` (26.8.x when this was written) answers 401 to the `backend-api` service account on the Admin REST API, so seeding, user lookups and the store owner role grant fail. Keycloak cannot be downgraded: after going back to an older tag, delete the Keycloak data volume. |

### Run the API from the command line instead

With the infrastructure from step 2 running and the migrations applied, you can run the API without Docker:

```bash
dotnet run --project src/Host/Host --launch-profile http
```

It listens on `http://localhost:6000` and opens Swagger. The committed configuration points at `localhost` and the ports Docker Compose publishes, so no further setup is needed.

### Visual Studio and Rider

Open `ModularMonolith.sln`. In Visual Studio set the `docker-compose` project as the startup project. Rider picks up the committed run configuration in `.run/`. Both start the same `host` service as step 4, using the infrastructure containers.

## Where things are

| What | Where |
| :-- | :-- |
| Swagger UI (Development only) | `http://localhost:5001/swagger` |
| Health probes | `/health/live`, `/health/ready`, `/health/startup`, `/health/dependencies` |
| Hangfire dashboard | `/hangfire` (requires the `hangfire:manage` scope, so sign in as an administrator) |
| Aspire Dashboard | `http://localhost:18888` |
| Keycloak admin console | `http://localhost:8080`, user `admin`, password `admin` |
| RabbitMQ management | `http://localhost:15672`, user `guest`, password `guest` |
| Redis Stack browser | `http://localhost:8001` |

## Your first requests

Create a store, add a product to it, then read the product back. Use the access token from the README's sign-in, and `Accept-Language: en` if you prefer English.

```bash
TOKEN=<your access token>
AUTH="Authorization: Bearer $TOKEN"
JSON='Content-Type: application/json'

# 1. Create your store (one store per owner, a second attempt returns 409)
curl -s -X POST http://localhost:5001/v1/stores/my -H "$AUTH" -H "$JSON" \
  -d '{"name":"My Store","description":"A store for trying the API.","address":"Istanbul Kadikoy"}'

# 2. Pick an active product template. The seeder creates some, but a template must be active to be used.
curl -s "http://localhost:5001/v1/product-templates/search?PageNumber=1&PageSize=5" -H "$AUTH"

# 3. Add a product to your store
curl -s -X POST http://localhost:5001/v1/stores/my/products -H "$AUTH" -H "$JSON" \
  -d '{"productTemplateId":"<template id>","name":"First product","description":"My first product.","quantity":7,"price":10.5}'

# 4. Read it back
curl -s http://localhost:5001/v1/products/<product id> -H "$AUTH"
```

Step 3 commits the product, an outbox row and an audit row in one transaction. The outbox processor publishes `ProductCreatedIntegrationEvent` over RabbitMQ and the Inventory module creates a stock level from it. Step 4 returns `availableQuantity: 7`, filled in by a synchronous inter-module request from Products to Inventory. If the product is read before Inventory has consumed the event, or Inventory is not running, the field is `0` and the read still succeeds.

Open the Aspire Dashboard (`http://localhost:18888`) and look at the traces for the two calls to see the whole path, including the hop through RabbitMQ. A failed call carries a `traceId` in its `ProblemDetails` body to look up there.

### Queued work: accept, queue, poll

Some calls do their work after they answer. A product export is the shortest to try with the administrator token (it holds `products:export`):

```bash
# Queue the export. The answer is 202 with the job, not the file.
curl -s -X POST http://localhost:5001/v1/products/exports -H "$AUTH"

# Poll until status is Succeeded (Queued, Running, Succeeded, Failed)
curl -s http://localhost:5001/v1/products/exports/<job id> -H "$AUTH"

# Download the CSV
curl -s http://localhost:5001/v1/products/exports/<job id>/download -H "$AUTH" -o products.csv
```

The call writes a job row and a queue message in one transaction, a consumer builds the file in the background, and the download answers 409 `NotReady` until the job has succeeded. The product import (`POST /v1/products/imports`, a spreadsheet upload) and the Inventory bulk adjustment (`POST /v1/stock-levels/bulk-adjustments`) follow the same shape. The outbox processor and RabbitMQ must be running for the job to leave `Queued`, which they are in the compose setup of the Quick start.

Imports, exports and product images keep their files in an S3-compatible object store. `docker-compose.yml` starts none, and `objectStorage.json` holds `CHANGE_ME` placeholders, so point `ObjectStorageOptions` at a service you run before you try them (any S3-compatible service works, with a public and a private bucket).

### Connect a store to a warehouse system

Releasing a stock reservation, pushing stock levels and the warehouse webhook go through a per-store warehouse connection. The quickest way to try them is the in-memory `Dummy` provider, which needs no server, no base address and no credential:

```bash
curl -s -X POST http://localhost:5001/v1/warehouse-connections -H "$AUTH" -H "$JSON" \
  -d '{"storeId":"<store id>","provider":"Dummy"}'
# the answer carries the webhookSecret (shown once) and the webhookPath to sign deliveries for
```

The system administrator may connect any store. A store owner connects their own active store with `POST /v1/warehouse-connections/my`, with a token issued after the store was approved (the route needs the `store-owner` role, which is granted asynchronously on approval). The `Dummy` provider is refused in Production. To exercise the HTTP providers, point a connection at an HTTPS server that answers the provider's wire shape; the address is checked, so a stub on your own machine needs `InventoryOptions.AllowPrivateWarehouseAddresses` set to `true` in the Development configuration (the validator rejects it in Production) and a certificate the host trusts. The wire shapes are the ones `JsonApiWarehouseGateway` and `FormApiWarehouseGateway` speak (`src/Modules/Inventory/Inventory.Infrastructure/Gateway/`), and the address policy is `WarehouseAddressPolicy`.

With the connection made, release a reservation of a product of that store, or change its stock, and the Dummy warehouse answers. To play the warehouse's webhook, sign the raw body with the `webhookSecret` (HMAC-SHA256, hex or base64, header `X-Warehouse-Signature`) and `POST` it to `webhookPath`:

```json
{ "deliveryId": "...", "reservationId": "<reservation id>", "status": "confirmed", "occurredOn": "<ISO 8601 time>", "providerReference": "..." }
```

`status` and `occurredOn` are optional (a body without a status is a confirmation), and `providerReference` is required only when the status confirms the reservation.

## Troubleshooting

| Symptom | Cause and fix |
| :-- | :-- |
| `network local_shared_network declared as external, but could not be found` | Run `docker network create local_shared_network` once. |
| The API container exits with `has N pending migration(s)` | Run `make ef-update-all`. |
| Login returns `429` | The OTP rate limit is one request per 15 seconds. Wait and retry. |
| Login returns `InvalidOtp` | The code is single use. Request a new one with `POST /otp/login`. |
| Keycloak realm changes do not show up | Keycloak skips the import when the realm exists. Delete `.containers/mm.keycloak` and start it again. |
| Port 5001 is already in use | Stop the other process, or run the API from the command line on port 6000 (README, Quick start). |
| An import, an export or an image upload cannot reach its files | These features need an S3-compatible object store. The compose file starts none and `objectStorage.json` holds `CHANGE_ME` placeholders. |
| A job stays `Queued` | Its queue message is published by the outbox processor over RabbitMQ and run by a consumer in a process that loads the module. Check `OutboxOptions.IsProcessor` and that RabbitMQ is up. |
| Startup fails naming `SecretProtectionOptions` and the development key | The checked-in `EncryptionKey` is accepted only when `ASPNETCORE_ENVIRONMENT` is `Development`. Set `SecretProtectionOptions__EncryptionKey` to base64 of 32 random bytes. |
| Creating a warehouse connection answers 400 about the address | The base address must be https, carry no user info or fragment, and not be `localhost` or a private, loopback, link-local or reserved address. For a local stub set `InventoryOptions__AllowPrivateWarehouseAddresses=true` (never in Production), or use the `Dummy` provider. |
| A call through a connection answers `WarehouseGatewayAddressNotAllowed` | The host name resolved to a non public address; the connect guard refused it before sending anything. |
| `POST /v1/warehouse-connections/my` answers 403 for a freshly approved store owner | The token was issued before the `store-owner` role was granted. Refresh the token or sign in again. |
| A stock reservation answers 409 `ReservationReadOnly` | The warehouse system reported a status this system has no mapping for. After checking with the warehouse what it really is, resolve it with `POST /v1/stock-reservations/{id}/resolve-read-only`. |
| A release answers 504 `WarehouseGatewayOutcomeUnknown` | The warehouse did not answer in time and the attempt marker stays. `POST /v1/stock-reservations/{id}/reconcile-release` asks the warehouse what became of it; a sweep does the same after `StockReleaseReconcileMinAgeSeconds`. |
