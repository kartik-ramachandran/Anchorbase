# Anchorbase Helm chart

Runs Anchorbase on Kubernetes: a Deployment with any number of replicas, a Service, and optionally an Ingress, a
volume for files, and a Service for Kafka clients.

## You need a PostgreSQL server

The chart does not install PostgreSQL. Bring PostgreSQL 15 or later, with pgvector for HNSW vector indexes:

| Cloud | PostgreSQL |
|---|---|
| Azure | Azure Database for PostgreSQL (Flexible Server) |
| AWS | RDS or Aurora PostgreSQL |
| Google Cloud | Cloud SQL or AlloyDB |
| Anywhere | Your own, or an operator such as CloudNativePG |

- Keep it in the same cloud region as the cluster.
- Turn on backups and point-in-time restore. The database holds every project and its audit log.
- The login needs `CREATEDB` (each project gets a database of its own) and `CREATEROLE` (the SQL editor and the BI
  login). The admin login on the managed services above has both.
- Every project database has its own small connection pool. With many active projects, raise `max_connections` or
  put a pooler in session mode in front. Transaction pooling breaks `LISTEN`, which realtime uses.

## Install

```
helm install anchorbase deploy/helm/anchorbase \
  --set config.Anchorbase__Region=nz-north \
  --set config.Anchorbase__PublicUrl=https://anchorbase.example.com \
  --set-string secrets.ConnectionStrings__Anchorbase='Host=pg.example.com;Database=anchorbase;Username=anchorbase;Password=...;SSL Mode=Require' \
  --set secrets.Anchorbase__AdminKey=$(openssl rand -hex 32) \
  --set secrets.Anchorbase__SigningKey=$(openssl rand -hex 32)
```

Or start from an example: [Azure](examples/values-azure.yaml), [AWS](examples/values-aws.yaml),
[Google Cloud](examples/values-gcp.yaml).

The chart refuses to render without a region, a connection string, an admin key and a signing key (or
`existingSecret`).

## Settings

Every Anchorbase setting is an environment variable with `__` for each level: `Anchorbase__Blobs__Provider`,
`ConnectionStrings__Anchorbase`. Put plain ones under `config` (a ConfigMap) and secret ones under `secrets` (a
Secret), or name your own Secret with `existingSecret`. Pods restart when either changes. All settings are in the
README's Configuration table and in [docs/DEPLOYMENT.md](../../../docs/DEPLOYMENT.md). [values.yaml](values.yaml)
explains each chart value.

## Files

| `Anchorbase__Blobs__Provider` | Where files go | Chart values |
|---|---|---|
| `disk` (default) | `/data` in the pod | `persistence.enabled: true`. With more than one replica, a ReadWriteMany volume |
| `s3` | AWS S3, or Google Cloud Storage, MinIO, R2 through `Anchorbase__Blobs__S3ServiceUrl` | none |
| `azure` | Azure Blob storage | none |

## Kafka

`kafka.enabled: true` turns on the Kafka protocol listener and adds a `LoadBalancer` Service on port 9092. Kafka
clients connect to particular brokers, so each server needs its own node id and address. The chart supports the
listener with one replica only. Set `kafka.advertisedHost` to the name that points at the Kafka Service, and use TLS
(`kafka.tls.existingSecret`) anywhere the network is not private.

## Security

The pod runs as the image's non-root user (1654) with a read-only root file system, no added capabilities and the
runtime's default seccomp profile. `/data` and `/tmp` are the only writable paths. The service account token is not
mounted.
