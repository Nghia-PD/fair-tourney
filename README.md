> [!NOTE]
> This project is in early development. The screenshot analysis flow works end to end (upload → S3 → SQS → Lambda → Bedrock → PostgreSQL), but most other features are still missing and things may change without notice.

# Fair-Tourney

A tournament management app for participants. It has two parts that are developed and run separately:

| Folder                 | What it is                                                  |
| ---------------------- | ----------------------------------------------------------- |
| `participant-web-app/` | React 19 + TypeScript + Vite web app for participants       |
| `backend/`             | ASP.NET Core 10 Web API, AWS Lambda functions and local infra |
| `docs/`                | Architecture decision records (`decisions/`) and diagrams (`graph/`) |

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Node.js](https://nodejs.org/) (LTS) and npm
- [Docker](https://www.docker.com/) with Docker Compose
- Optional tools:
  - `dotnet tool install --global dotnet-ef` to add EF Core migrations
  - `dotnet tool install --global Amazon.Lambda.Tools` to package Lambda functions

## Getting started

### Backend

Local infrastructure runs in Docker (see `backend/compose.yaml`):

- **PostgreSQL 18** on `localhost:5433`, database `fair_tourney`, user/password `postgres`/`postgres`
- **Floci**, a local AWS emulator, on `localhost:4566`. Its init scripts in `backend/floci/init/ready.d/` create the S3 bucket, SQS queue and Lambda function.

#### Bedrock API key (optional)

The screenshot Lambda sends each screenshot to Amazon Bedrock for analysis. Without a key it falls back to Floci's Bedrock stub, which is enough to check the pipeline runs but does not return real verdicts. To use real Bedrock:

1. In the [Amazon Bedrock console](https://console.aws.amazon.com/bedrock/), switch to the **Asia Pacific (Sydney) `ap-southeast-2`** region (the endpoint set in `backend/floci/init/ready.d/resources.env`).
2. Make sure your account has access to the model in `BEDROCK_MODEL_ID` (currently `global.amazon.nova-2-lite-v1:0`).
3. Go to **API keys** and generate a key. A short-term key expires after a few hours; a long-term key lasts until the expiry you choose.
4. Create `backend/floci/init/ready.d/local.env` with that key:

   ```bash
   AWS_BEARER_TOKEN_BEDROCK=<your-bedrock-api-key>
   ```

`local.env` is gitignored, so never commit the key or put it in `resources.env`. The setup script only reads it when Floci first creates the Lambda, so after adding or changing the key, recreate the Floci container (`docker compose up -d --force-recreate floci`).

Real Bedrock calls are billed to your AWS account.

#### Run it

```bash
cd backend

# Package the screenshot Lambda so Floci can deploy it (needed for analysis; without it, uploads still work)
dotnet lambda package --project-location src/Functions/Screenshots -o floci/artifacts/functions.zip

# Run everything (API at http://localhost:5128)
docker compose up --build

# ...or run only the infrastructure and start the API from the SDK
docker compose up -d postgres floci
dotnet run --project src/Api      # http://localhost:5128, https://localhost:7214
dotnet watch --project src/Api    # with hot reload
```

In Development the API applies pending EF Core migrations at startup, and OpenAPI docs are enabled.

To add a migration:

```bash
dotnet ef migrations add <Name> --project src/Infrastructure --startup-project src/Api --output-dir Data/Migrations
```

### Frontend

```bash
cd participant-web-app
npm install
npm run dev       # Vite dev server with HMR
npm run build     # Type-check and build for production
npm run lint      # ESLint
npm run preview   # Preview the production build
```

No proxy is set up between the frontend and the backend yet.

## Backend architecture

The backend follows Clean Architecture with CQRS, based on [jasontaylordev/CleanArchitecture](https://github.com/jasontaylordev/CleanArchitecture):

- `src/Domain`: entities and business rules
- `src/Application`: use cases, command/query handlers, validators and interfaces
- `src/Infrastructure`: EF Core (PostgreSQL), storage and other implementations
- `src/Api`: MVC controllers and startup
- `src/Functions`: AWS Lambda functions (for example `Screenshots`, which processes screenshot chunks from SQS)

See [`CLAUDE.md`](CLAUDE.md) for detailed conventions and [`docs/decisions/`](docs/decisions/) for design decisions.
