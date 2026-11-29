import { useCallback, useEffect, useState } from "react"
import {
  ArrowRightLeftIcon,
  GaugeIcon,
  LockIcon,
  PlusIcon,
  RefreshCwIcon,
  SaveIcon,
  Trash2Icon,
} from "lucide-react"
import { toast } from "sonner"

import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Progress } from "@/components/ui/progress"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import { Separator } from "@/components/ui/separator"
import { Switch } from "@/components/ui/switch"
import { useTranslation } from "@/i18n"
import {
  api,
  type BucketEncryption,
  type BucketEncryptionAlgorithm,
  type BucketQuotaResponse,
  type BucketReplicationRule,
  type QuotaMode,
  type StorageClassProfile,
} from "@/lib/api-client"
import { formatBytes, formatNumber } from "@/lib/formatters"
import { cn } from "@/lib/utils"

type ByteUnit = "B" | "MiB" | "GiB"
const DEFAULT_STORAGE_CLASS = "__default__"

export function BucketEncryptionPanel({ bucketName }: { bucketName: string }) {
  const { t } = useTranslation()
  const [config, setConfig] = useState<BucketEncryption | null>(null)
  const [algorithm, setAlgorithm] = useState<BucketEncryptionAlgorithm>("AES256")
  const [kmsMasterKeyId, setKmsMasterKeyId] = useState("")
  const [bucketKeyEnabled, setBucketKeyEnabled] = useState(false)
  const [loading, setLoading] = useState(false)
  const [saving, setSaving] = useState(false)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      const next = await api.bucketEncryption(bucketName)
      setConfig(next)
      setAlgorithm(next.sseAlgorithm === "aws:kms" ? "aws:kms" : "AES256")
      setKmsMasterKeyId(next.kmsMasterKeyId ?? "")
      setBucketKeyEnabled(next.bucketKeyEnabled)
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.encryption.errors.loadFailed")
      )
    } finally {
      setLoading(false)
    }
  }, [bucketName, t])

  useEffect(() => {
    void load()
  }, [load])

  const save = async () => {
    setSaving(true)
    try {
      const saved = await api.putBucketEncryption(bucketName, {
        sseAlgorithm: algorithm,
        kmsMasterKeyId: algorithm === "aws:kms" ? kmsMasterKeyId.trim() || null : null,
        bucketKeyEnabled,
      })
      setConfig(saved)
      setAlgorithm(saved.sseAlgorithm === "aws:kms" ? "aws:kms" : "AES256")
      setKmsMasterKeyId(saved.kmsMasterKeyId ?? "")
      setBucketKeyEnabled(saved.bucketKeyEnabled)
      toast.success(t("bucketDetail.encryption.toast.saved"))
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.encryption.errors.saveFailed")
      )
    } finally {
      setSaving(false)
    }
  }

  const remove = async () => {
    setSaving(true)
    try {
      await api.deleteBucketEncryption(bucketName)
      setConfig({ enabled: false, sseAlgorithm: null, kmsMasterKeyId: null, bucketKeyEnabled: false })
      setAlgorithm("AES256")
      setKmsMasterKeyId("")
      setBucketKeyEnabled(false)
      toast.success(t("bucketDetail.encryption.toast.deleted"))
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.encryption.errors.deleteFailed")
      )
    } finally {
      setSaving(false)
    }
  }

  return (
    <section className="rounded-lg border bg-card p-5 text-card-foreground shadow-xs">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
        <div>
          <div className="flex items-center gap-2">
            <LockIcon className="size-4 text-primary" />
            <h2 className="text-base font-semibold">{t("bucketDetail.encryption.title")}</h2>
          </div>
          <p className="mt-1 text-sm text-muted-foreground">
            {t("bucketDetail.encryption.description")}
          </p>
        </div>
        <Badge variant={config?.enabled ? "default" : "outline"}>
          {config?.enabled
            ? `${t("bucketDetail.encryption.status.enabled")} (${config.sseAlgorithm})`
            : t("common.states.notConfigured")}
        </Badge>
      </div>

      <Separator className="my-5" />

      <div className="grid max-w-2xl gap-4">
        <label className="grid gap-1.5 text-sm">
          {t("bucketDetail.encryption.fields.algorithm")}
          <Select
            value={algorithm}
            onValueChange={(value) => setAlgorithm(value as BucketEncryptionAlgorithm)}
          >
            <SelectTrigger className="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="AES256">{t("bucketDetail.encryption.algorithms.aes256")}</SelectItem>
              <SelectItem value="aws:kms">{t("bucketDetail.encryption.algorithms.kms")}</SelectItem>
            </SelectContent>
          </Select>
        </label>

        {algorithm === "aws:kms" ? (
          <label className="grid gap-1.5 text-sm">
            {t("bucketDetail.encryption.fields.kmsKeyId")}
            <Input
              value={kmsMasterKeyId}
              onChange={(event) => setKmsMasterKeyId(event.target.value)}
              placeholder={t("bucketDetail.encryption.fields.kmsKeyIdPlaceholder")}
            />
          </label>
        ) : null}

        <div className="flex items-center justify-between gap-4 rounded-md border bg-muted/30 p-3">
          <div>
            <div className="text-sm font-medium">
              {t("bucketDetail.encryption.fields.bucketKeyEnabled")}
            </div>
            <div className="text-xs text-muted-foreground">
              {t("bucketDetail.encryption.fields.bucketKeyHint")}
            </div>
          </div>
          <Switch checked={bucketKeyEnabled} onCheckedChange={setBucketKeyEnabled} />
        </div>
      </div>

      <div className="mt-6 flex flex-wrap justify-end gap-2">
        <Button variant="outline" onClick={load} disabled={loading || saving}>
          <RefreshCwIcon className={loading ? "animate-spin" : ""} />
          {t("common.actions.refresh")}
        </Button>
        {config?.enabled ? (
          <Button variant="destructive" onClick={remove} disabled={saving}>
            <Trash2Icon />
            {t("bucketDetail.encryption.actions.delete")}
          </Button>
        ) : null}
        <Button onClick={save} disabled={saving}>
          <SaveIcon />
          {t("common.actions.save")}
        </Button>
      </div>
    </section>
  )
}

export function BucketQuotaPanel({ bucketName }: { bucketName: string }) {
  const { t } = useTranslation()
  const [data, setData] = useState<BucketQuotaResponse | null>(null)
  const [mode, setMode] = useState<QuotaMode>("Hard")
  const [maxBytesInput, setMaxBytesInput] = useState("")
  const [byteUnit, setByteUnit] = useState<ByteUnit>("GiB")
  const [maxObjectsInput, setMaxObjectsInput] = useState("")
  const [loading, setLoading] = useState(false)
  const [saving, setSaving] = useState(false)

  const applyData = (next: BucketQuotaResponse) => {
    setData(next)
    const quota = next.quota
    setMode(quota?.mode === "Soft" ? "Soft" : "Hard")
    if (quota?.maxBytes !== null && quota?.maxBytes !== undefined) {
      const decomposed = decomposeBytes(quota.maxBytes)
      setMaxBytesInput(String(decomposed.value))
      setByteUnit(decomposed.unit)
    } else {
      setMaxBytesInput("")
      setByteUnit("GiB")
    }
    setMaxObjectsInput(
      quota?.maxObjects !== null && quota?.maxObjects !== undefined ? String(quota.maxObjects) : ""
    )
  }

  const load = useCallback(async () => {
    setLoading(true)
    try {
      const next = await api.bucketQuota(bucketName)
      applyData(next)
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.quota.errors.loadFailed")
      )
    } finally {
      setLoading(false)
    }
  }, [bucketName, t])

  useEffect(() => {
    void load()
  }, [load])

  const save = async () => {
    const maxBytes = parseQuotaBytes(maxBytesInput, byteUnit)
    if (maxBytes === "invalid") {
      toast.error(t("iam.quotas.errors.invalidBytes"))
      return
    }
    const maxObjects = parseQuotaCount(maxObjectsInput)
    if (maxObjects === "invalid") {
      toast.error(t("iam.quotas.errors.invalidObjects"))
      return
    }
    if (maxBytes === null && maxObjects === null) {
      toast.error(t("iam.quotas.errors.atLeastOneLimit"))
      return
    }

    setSaving(true)
    try {
      const saved = await api.putBucketQuota(bucketName, { maxBytes, maxObjects, mode })
      applyData(saved)
      toast.success(t("bucketDetail.quota.toast.saved"))
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.quota.errors.saveFailed")
      )
    } finally {
      setSaving(false)
    }
  }

  const remove = async () => {
    setSaving(true)
    try {
      await api.deleteBucketQuota(bucketName)
      await load()
      toast.success(t("bucketDetail.quota.toast.deleted"))
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.quota.errors.deleteFailed")
      )
    } finally {
      setSaving(false)
    }
  }

  const usedBytes = data?.usage.usedBytes ?? 0
  const usedObjects = data?.usage.usedObjects ?? 0
  const limitBytes = data?.quota?.maxBytes ?? null
  const limitObjects = data?.quota?.maxObjects ?? null
  const bytePct = limitBytes && limitBytes > 0 ? Math.min(100, (usedBytes / limitBytes) * 100) : 0
  const objectPct =
    limitObjects && limitObjects > 0 ? Math.min(100, (usedObjects / limitObjects) * 100) : 0

  return (
    <section className="rounded-lg border bg-card text-card-foreground shadow-xs">
      <div className="grid gap-0 xl:grid-cols-[0.9fr_1.1fr]">
        <div className="border-b p-5 xl:border-r xl:border-b-0">
          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-2">
              <GaugeIcon className="size-4 text-primary" />
              <h2 className="text-base font-semibold">{t("bucketDetail.quota.usageTitle")}</h2>
            </div>
            <Badge variant={data?.quota ? "default" : "outline"}>
              {data?.quota
                ? t(`iam.quotas.modes.${data.quota.mode.toLowerCase()}`, {
                    defaultValue: data.quota.mode,
                  })
                : t("common.states.notConfigured")}
            </Badge>
          </div>
          <p className="mt-1 text-sm text-muted-foreground">
            {t("bucketDetail.quota.usageDescription")}
          </p>
          <Separator className="my-5" />

          <div className="space-y-4">
            <div className="rounded-md border bg-muted/30 p-4">
              <div className="flex items-center justify-between text-sm">
                <span className="font-medium">{t("iam.quotas.usage.storage")}</span>
                <span className="font-mono text-xs text-muted-foreground">
                  {formatBytes(usedBytes)}
                  {limitBytes !== null
                    ? ` / ${formatBytes(limitBytes)} (${bytePct.toFixed(1)}%)`
                    : ` · ${t("iam.quotas.unlimited")}`}
                </span>
              </div>
              <Progress
                value={limitBytes !== null ? bytePct : 0}
                className={cn(
                  "mt-2.5 h-2.5",
                  bytePct >= 100
                    ? "[&_[data-slot=progress-indicator]]:bg-destructive"
                    : bytePct >= 80
                      ? "[&_[data-slot=progress-indicator]]:bg-amber-500"
                      : "[&_[data-slot=progress-indicator]]:bg-emerald-600"
                )}
              />
            </div>

            <div className="rounded-md border bg-muted/30 p-4">
              <div className="flex items-center justify-between text-sm">
                <span className="font-medium">{t("iam.quotas.usage.objects")}</span>
                <span className="font-mono text-xs text-muted-foreground">
                  {formatNumber(usedObjects)}
                  {limitObjects !== null
                    ? ` / ${formatNumber(limitObjects)} (${objectPct.toFixed(1)}%)`
                    : ` · ${t("iam.quotas.unlimited")}`}
                </span>
              </div>
              <Progress
                value={limitObjects !== null ? objectPct : 0}
                className={cn(
                  "mt-2.5 h-2.5",
                  objectPct >= 100
                    ? "[&_[data-slot=progress-indicator]]:bg-destructive"
                    : objectPct >= 80
                      ? "[&_[data-slot=progress-indicator]]:bg-amber-500"
                      : "[&_[data-slot=progress-indicator]]:bg-sky-600"
                )}
              />
            </div>
          </div>
        </div>

        <div className="p-5">
          <h2 className="text-base font-semibold">{t("bucketDetail.quota.configTitle")}</h2>
          <p className="mt-1 text-sm text-muted-foreground">
            {t("bucketDetail.quota.configDescription")}
          </p>
          <Separator className="my-5" />

          <div className="space-y-4">
            <label className="grid gap-1.5 text-sm">
              {t("iam.quotas.fields.mode")}
              <Select value={mode} onValueChange={(v) => setMode(v as QuotaMode)}>
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="Hard">{t("iam.quotas.modes.hard")}</SelectItem>
                  <SelectItem value="Soft">{t("iam.quotas.modes.soft")}</SelectItem>
                </SelectContent>
              </Select>
            </label>

            <div className="grid gap-1.5 text-sm">
              <span>{t("iam.quotas.fields.maxBytes")}</span>
              <div className="flex gap-2">
                <Input
                  type="number"
                  min={0}
                  step="any"
                  value={maxBytesInput}
                  onChange={(event) => setMaxBytesInput(event.target.value)}
                  placeholder={t("iam.quotas.unlimited")}
                />
                <Select value={byteUnit} onValueChange={(v) => setByteUnit(v as ByteUnit)}>
                  <SelectTrigger className="w-28 shrink-0">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="B">Bytes</SelectItem>
                    <SelectItem value="MiB">MiB</SelectItem>
                    <SelectItem value="GiB">GiB</SelectItem>
                  </SelectContent>
                </Select>
              </div>
            </div>

            <label className="grid gap-1.5 text-sm">
              {t("iam.quotas.fields.maxObjects")}
              <Input
                type="number"
                min={0}
                step={1}
                value={maxObjectsInput}
                onChange={(event) => setMaxObjectsInput(event.target.value)}
                placeholder={t("iam.quotas.unlimited")}
              />
            </label>
          </div>

          <div className="mt-6 flex flex-wrap justify-end gap-2">
            <Button variant="outline" onClick={load} disabled={loading || saving}>
              <RefreshCwIcon className={loading ? "animate-spin" : ""} />
              {t("common.actions.refresh")}
            </Button>
            {data?.quota ? (
              <Button variant="destructive" onClick={remove} disabled={saving}>
                <Trash2Icon />
                {t("iam.quotas.actions.remove")}
              </Button>
            ) : null}
            <Button onClick={save} disabled={saving}>
              <SaveIcon />
              {t("common.actions.save")}
            </Button>
          </div>
        </div>
      </div>
    </section>
  )
}

export function BucketReplicationPanel({ bucketName }: { bucketName: string }) {
  const { t } = useTranslation()
  const [role, setRole] = useState("")
  const [rules, setRules] = useState<BucketReplicationRule[]>([])
  const [storageClasses, setStorageClasses] = useState<StorageClassProfile[]>([])
  const [loading, setLoading] = useState(false)
  const [saving, setSaving] = useState(false)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      const [config, classes] = await Promise.all([
        api.bucketReplication(bucketName),
        api.storageClasses().catch(() => [] as StorageClassProfile[]),
      ])
      setRole(config.role ?? "")
      setRules(config.rules ?? [])
      setStorageClasses(classes)
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.replication.errors.loadFailed")
      )
    } finally {
      setLoading(false)
    }
  }, [bucketName, t])

  useEffect(() => {
    void load()
  }, [load])

  const addRule = () => {
    const nextIndex = rules.length + 1
    setRules([
      ...rules,
      {
        id: `replication-rule-${nextIndex}`,
        priority: nextIndex,
        status: "Enabled",
        prefix: "",
        tags: null,
        deleteMarkerReplicationStatus: "Disabled",
        destination: {
          bucket: "",
          storageClass: null,
          endpoint: null,
          region: null,
          accessKey: null,
          secretKey: null,
        },
      },
    ])
  }

  const updateRule = (index: number, patch: Partial<BucketReplicationRule>) => {
    setRules((current) =>
      current.map((rule, idx) => (idx === index ? { ...rule, ...patch } : rule))
    )
  }

  const updateDestination = (
    index: number,
    patch: Partial<BucketReplicationRule["destination"]>
  ) => {
    setRules((current) =>
      current.map((rule, idx) =>
        idx === index ? { ...rule, destination: { ...rule.destination, ...patch } } : rule
      )
    )
  }

  const removeRule = (index: number) => {
    setRules((current) => current.filter((_, idx) => idx !== index))
  }

  const save = async () => {
    if (rules.length === 0) {
      toast.error(t("bucketDetail.replication.errors.rulesRequired"))
      return
    }
    for (const rule of rules) {
      if (!rule.id.trim()) {
        toast.error(t("bucketDetail.replication.errors.ruleIdRequired"))
        return
      }
      if (!rule.destination.bucket.trim()) {
        toast.error(t("bucketDetail.replication.errors.destinationBucketRequired"))
        return
      }
    }

    setSaving(true)
    try {
      const normalizedRules: BucketReplicationRule[] = rules.map((rule, idx) => ({
        id: rule.id.trim(),
        priority: Number.isFinite(rule.priority) && rule.priority >= 1 ? rule.priority : idx + 1,
        status: rule.status === "Disabled" ? "Disabled" : "Enabled",
        prefix: rule.prefix ?? "",
        tags: rule.tags ?? null,
        deleteMarkerReplicationStatus:
          rule.deleteMarkerReplicationStatus === "Enabled" ? "Enabled" : "Disabled",
        destination: {
          bucket: rule.destination.bucket.trim(),
          storageClass: rule.destination.storageClass?.trim() || null,
          endpoint: rule.destination.endpoint?.trim() || null,
          region: rule.destination.region?.trim() || null,
          accessKey: rule.destination.accessKey?.trim() || null,
          secretKey: rule.destination.secretKey?.trim() || null,
        },
      }))

      const saved = await api.putBucketReplication(bucketName, {
        role: role.trim(),
        rules: normalizedRules,
      })
      setRole(saved.role ?? "")
      setRules(saved.rules ?? [])
      toast.success(t("bucketDetail.replication.toast.saved"))
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.replication.errors.saveFailed")
      )
    } finally {
      setSaving(false)
    }
  }

  const deleteConfig = async () => {
    setSaving(true)
    try {
      await api.deleteBucketReplication(bucketName)
      setRole("")
      setRules([])
      toast.success(t("bucketDetail.replication.toast.deleted"))
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("bucketDetail.replication.errors.deleteFailed")
      )
    } finally {
      setSaving(false)
    }
  }

  return (
    <section className="rounded-lg border bg-card p-5 text-card-foreground shadow-xs">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
        <div>
          <div className="flex items-center gap-2">
            <ArrowRightLeftIcon className="size-4 text-primary" />
            <h2 className="text-base font-semibold">{t("bucketDetail.replication.title")}</h2>
          </div>
          <p className="mt-1 text-sm text-muted-foreground">
            {t("bucketDetail.replication.description")}
          </p>
        </div>
        <div className="flex items-center gap-2">
          <Badge variant="outline">
            {t("bucketDetail.replication.ruleCount", { count: rules.length })}
          </Badge>
          <Button variant="outline" size="sm" onClick={addRule}>
            <PlusIcon />
            {t("bucketDetail.replication.actions.addRule")}
          </Button>
        </div>
      </div>

      <Separator className="my-5" />

      <div className="mb-5 max-w-xl">
        <label className="grid gap-1.5 text-sm">
          {t("bucketDetail.replication.fields.role")}
          <Input
            value={role}
            onChange={(event) => setRole(event.target.value)}
            placeholder="arn:aws:iam::000000000000:role/replication-role"
          />
        </label>
      </div>

      {rules.length === 0 ? (
        <div className="rounded-lg border border-dashed p-6 text-center text-sm text-muted-foreground">
          {t("bucketDetail.replication.empty")}
        </div>
      ) : (
        <div className="space-y-4">
          {rules.map((rule, index) => (
            <div key={index} className="rounded-lg border bg-muted/20 p-4">
              <div className="mb-3 flex items-center justify-between gap-2">
                <div className="flex items-center gap-2">
                  <span className="text-sm font-semibold">
                    {t("bucketDetail.replication.ruleTitle", { index: index + 1 })}
                  </span>
                  <Badge variant={rule.status === "Enabled" ? "default" : "outline"}>
                    {rule.status}
                  </Badge>
                </div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() => removeRule(index)}
                  className="text-destructive hover:text-destructive"
                >
                  <Trash2Icon />
                  {t("bucketDetail.replication.actions.removeRule")}
                </Button>
              </div>

              <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-5">
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.id")}
                  <Input
                    value={rule.id}
                    onChange={(event) => updateRule(index, { id: event.target.value })}
                    placeholder="replicate-all"
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.priority")}
                  <Input
                    type="number"
                    min={1}
                    value={rule.priority}
                    onChange={(event) =>
                      updateRule(index, {
                        priority: Math.max(1, Number.parseInt(event.target.value, 10) || 1),
                      })
                    }
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.status")}
                  <Select
                    value={rule.status}
                    onValueChange={(value) => updateRule(index, { status: value })}
                  >
                    <SelectTrigger className="w-full">
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="Enabled">{t("accessKeys.table.status.enabled")}</SelectItem>
                      <SelectItem value="Disabled">{t("accessKeys.table.status.disabled")}</SelectItem>
                    </SelectContent>
                  </Select>
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.prefix")}
                  <Input
                    value={rule.prefix}
                    onChange={(event) => updateRule(index, { prefix: event.target.value })}
                    placeholder={t("bucketDetail.replication.fields.prefixPlaceholder")}
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.deleteMarkers")}
                  <Select
                    value={rule.deleteMarkerReplicationStatus}
                    onValueChange={(value) =>
                      updateRule(index, { deleteMarkerReplicationStatus: value })
                    }
                  >
                    <SelectTrigger className="w-full">
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="Disabled">{t("accessKeys.table.status.disabled")}</SelectItem>
                      <SelectItem value="Enabled">{t("accessKeys.table.status.enabled")}</SelectItem>
                    </SelectContent>
                  </Select>
                </label>
              </div>

              <Separator className="my-3" />

              <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-3">
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.destinationBucket")}
                  <Input
                    value={rule.destination.bucket}
                    onChange={(event) =>
                      updateDestination(index, { bucket: event.target.value })
                    }
                    placeholder="replica-bucket"
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.storageClass")}
                  <Select
                    value={rule.destination.storageClass || DEFAULT_STORAGE_CLASS}
                    onValueChange={(value) =>
                      updateDestination(index, {
                        storageClass: value === DEFAULT_STORAGE_CLASS ? null : value,
                      })
                    }
                  >
                    <SelectTrigger className="w-full">
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value={DEFAULT_STORAGE_CLASS}>
                        {t("bucketDetail.replication.fields.defaultStorageClass")}
                      </SelectItem>
                      {storageClasses.map((sc) => (
                        <SelectItem key={sc.name} value={sc.name}>
                          {sc.name} ({sc.tier})
                        </SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.remoteEndpoint")}
                  <Input
                    value={rule.destination.endpoint ?? ""}
                    onChange={(event) =>
                      updateDestination(index, { endpoint: event.target.value || null })
                    }
                    placeholder={t("bucketDetail.replication.fields.remoteEndpointPlaceholder")}
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.remoteRegion")}
                  <Input
                    value={rule.destination.region ?? ""}
                    onChange={(event) =>
                      updateDestination(index, { region: event.target.value || null })
                    }
                    placeholder="us-east-1"
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.remoteAccessKey")}
                  <Input
                    value={rule.destination.accessKey ?? ""}
                    onChange={(event) =>
                      updateDestination(index, { accessKey: event.target.value || null })
                    }
                    placeholder={t("bucketDetail.replication.fields.optional")}
                  />
                </label>
                <label className="grid gap-1 text-xs font-medium">
                  {t("bucketDetail.replication.fields.remoteSecretKey")}
                  <Input
                    type="password"
                    value={rule.destination.secretKey ?? ""}
                    onChange={(event) =>
                      updateDestination(index, { secretKey: event.target.value || null })
                    }
                    placeholder={t("bucketDetail.replication.fields.optional")}
                  />
                </label>
              </div>
            </div>
          ))}
        </div>
      )}

      <div className="mt-6 flex flex-wrap justify-end gap-2">
        <Button variant="outline" onClick={load} disabled={loading || saving}>
          <RefreshCwIcon className={loading ? "animate-spin" : ""} />
          {t("common.actions.refresh")}
        </Button>
        <Button variant="destructive" onClick={deleteConfig} disabled={saving}>
          <Trash2Icon />
          {t("bucketDetail.replication.actions.deleteConfig")}
        </Button>
        <Button onClick={save} disabled={saving || rules.length === 0}>
          <SaveIcon />
          {t("common.actions.save")}
        </Button>
      </div>
    </section>
  )
}

function decomposeBytes(bytes: number): { value: number; unit: ByteUnit } {
  const gib = 1024 * 1024 * 1024
  const mib = 1024 * 1024
  if (bytes > 0 && bytes % gib === 0) {
    return { value: bytes / gib, unit: "GiB" }
  }
  if (bytes > 0 && bytes % mib === 0) {
    return { value: bytes / mib, unit: "MiB" }
  }
  return { value: bytes, unit: "B" }
}

function parseQuotaBytes(raw: string, unit: ByteUnit): number | null | "invalid" {
  const trimmed = raw.trim()
  if (!trimmed) {
    return null
  }
  const num = Number(trimmed)
  if (!Number.isFinite(num) || num <= 0) {
    return "invalid"
  }
  const multiplier = unit === "GiB" ? 1024 * 1024 * 1024 : unit === "MiB" ? 1024 * 1024 : 1
  return Math.round(num * multiplier)
}

function parseQuotaCount(raw: string): number | null | "invalid" {
  const trimmed = raw.trim()
  if (!trimmed) {
    return null
  }
  const num = Number(trimmed)
  if (!Number.isInteger(num) || num <= 0) {
    return "invalid"
  }
  return num
}
