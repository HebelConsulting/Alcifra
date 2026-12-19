# In-cluster OpenBao (kiosk, ADR 0485): pebbledb storage backend + a PVC so state (KV, DB engine + the rotated
# alcifra password, AppRole, transit, PKI certs) survives restarts. NOT production-hardened (single unseal
# key persisted to the data volume for hands-off restart; no TLS).
# OpenBao 2.7 removed the file backend (#1732); the entrypoint migrates a 2.6 volume's /openbao/file into
# /openbao/pebbledb once before the server starts.
# Plugin directory for the external KMS seal plugins (the AWS install's awskms seal, declared in the chart
# template when enabled). OCI plugins are downloaded on startup; the directory sits on the data PVC.
plugin_directory = "/openbao/plugins"
plugin_auto_download = true

storage "pebbledb" {
  path = "/openbao/pebbledb"
}

listener "tcp" {
  address     = "0.0.0.0:8200"
  tls_disable = true
}

api_addr = "http://127.0.0.1:8200"
ui       = true
