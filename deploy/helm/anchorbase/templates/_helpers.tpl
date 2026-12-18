{{/* The chart's name. */}}
{{- define "anchorbase.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/* The release's full name, used for every object. */}}
{{- define "anchorbase.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{- define "anchorbase.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "anchorbase.labels" -}}
helm.sh/chart: {{ include "anchorbase.chart" . }}
{{ include "anchorbase.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "anchorbase.selectorLabels" -}}
app.kubernetes.io/name: {{ include "anchorbase.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "anchorbase.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "anchorbase.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{/* The Secret the pods read their secret settings from. */}}
{{- define "anchorbase.secretName" -}}
{{- default (include "anchorbase.fullname" .) .Values.existingSecret }}
{{- end }}

{{/* The storage provider, lower case: disk, s3 or azure. */}}
{{- define "anchorbase.blobProvider" -}}
{{- default "disk" (index .Values.config "Anchorbase__Blobs__Provider") | toString | lower }}
{{- end }}

{{- define "anchorbase.image" -}}
{{- printf "%s:%s" .Values.image.repository (default .Chart.AppVersion .Values.image.tag) }}
{{- end }}

{{/* Stops the render with a clear message when required settings are missing or contradict each other. */}}
{{- define "anchorbase.validate" -}}
{{- if not (index .Values.config "Anchorbase__Region") }}
{{- fail "config.Anchorbase__Region is required: name this deployment's region, e.g. nz-north." }}
{{- end }}
{{- if not .Values.existingSecret }}
{{- range $key := list "ConnectionStrings__Anchorbase" "Anchorbase__AdminKey" "Anchorbase__SigningKey" }}
{{- if not (index $.Values.secrets $key) }}
{{- fail (printf "secrets.%s is required (or set existingSecret)." $key) }}
{{- end }}
{{- end }}
{{- if hasPrefix "Data Source=" (toString (index .Values.secrets "ConnectionStrings__Anchorbase")) }}
{{- fail "secrets.ConnectionStrings__Anchorbase points at SQLite. Use PostgreSQL in a cluster: Host=...;Database=...;Username=...;Password=..." }}
{{- end }}
{{- end }}
{{- if and .Values.kafka.enabled (gt (int .Values.replicaCount) 1) }}
{{- fail "kafka.enabled needs replicaCount 1: each Kafka broker needs its own node id and advertised address, which a Deployment cannot give its pods." }}
{{- end }}
{{- if and .Values.kafka.enabled (not .Values.kafka.advertisedHost) }}
{{- fail "kafka.advertisedHost is required when kafka.enabled: the name Kafka clients connect to." }}
{{- end }}
{{- end }}
