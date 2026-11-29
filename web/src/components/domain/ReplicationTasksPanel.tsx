import { useCallback, useEffect, useState } from "react"
import { ArrowRightLeftIcon, RefreshCwIcon, RotateCwIcon } from "lucide-react"
import { toast } from "sonner"

import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import { useTranslation } from "@/i18n"
import { api, type ReplicationSummary } from "@/lib/api-client"
import { formatDateTime, formatNumber } from "@/lib/formatters"
import { cn } from "@/lib/utils"

const STATUS_ALL = "__all__"

export function ReplicationTasksPanel({ refreshToken }: { refreshToken?: number }) {
  const { t } = useTranslation()
  const [summary, setSummary] = useState<ReplicationSummary | null>(null)
  const [statusFilter, setStatusFilter] = useState<string>(STATUS_ALL)
  const [loading, setLoading] = useState(false)
  const [retryingTaskId, setRetryingTaskId] = useState<string | null>(null)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      const next = await api.replicationTasks(
        statusFilter === STATUS_ALL ? undefined : statusFilter,
        200
      )
      setSummary(next)
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("cluster.replication.errors.loadFailed")
      )
    } finally {
      setLoading(false)
    }
  }, [statusFilter, t])

  useEffect(() => {
    void load()
  }, [load, refreshToken])

  const retryTask = async (taskId: string) => {
    setRetryingTaskId(taskId)
    try {
      await api.retryReplicationTask(taskId)
      toast.success(t("cluster.replication.toast.retried"))
      await load()
    } catch (error) {
      toast.error(
        error instanceof Error ? error.message : t("cluster.replication.errors.retryFailed")
      )
    } finally {
      setRetryingTaskId(null)
    }
  }

  const tasks = summary?.tasks ?? []

  return (
    <section className="min-w-0 rounded-[1.15rem] border border-slate-200/80 bg-white p-4 text-slate-950 shadow-[0_18px_45px_rgba(15,23,42,0.06)] dark:border-border dark:bg-card dark:text-card-foreground">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div className="flex min-w-0 items-center gap-2">
          <ArrowRightLeftIcon className="size-3.5 text-slate-700 dark:text-muted-foreground" />
          <span className="truncate text-xs font-bold tracking-tight">
            {t("cluster.replication.title")}
          </span>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <Badge variant="outline" className="rounded-full">
            {t("cluster.replication.counts.pending", {
              count: formatNumber(summary?.pendingCount ?? 0),
            })}
          </Badge>
          <Badge
            variant="outline"
            className="rounded-full border-emerald-200 bg-emerald-50 text-emerald-700 dark:bg-emerald-950/30 dark:text-emerald-300"
          >
            {t("cluster.replication.counts.completed", {
              count: formatNumber(summary?.completedCount ?? 0),
            })}
          </Badge>
          <Badge
            variant="outline"
            className={cn(
              "rounded-full",
              (summary?.failedCount ?? 0) > 0 &&
                "border-amber-200 bg-amber-50 text-amber-700 dark:bg-amber-950/30 dark:text-amber-300"
            )}
          >
            {t("cluster.replication.counts.failed", {
              count: formatNumber(summary?.failedCount ?? 0),
            })}
          </Badge>

          <Select value={statusFilter} onValueChange={setStatusFilter}>
            <SelectTrigger className="h-8 w-36 text-xs">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value={STATUS_ALL}>{t("cluster.replication.filters.all")}</SelectItem>
              <SelectItem value="PENDING">{t("cluster.replication.statuses.pending")}</SelectItem>
              <SelectItem value="COMPLETED">
                {t("cluster.replication.statuses.completed")}
              </SelectItem>
              <SelectItem value="FAILED">{t("cluster.replication.statuses.failed")}</SelectItem>
            </SelectContent>
          </Select>

          <Button variant="outline" size="sm" onClick={load} disabled={loading}>
            <RefreshCwIcon className={loading ? "animate-spin" : ""} />
            {t("common.actions.refresh")}
          </Button>
        </div>
      </div>

      <div className="mt-4">
        {loading && !summary ? (
          <div className="rounded-lg border border-dashed p-5 text-sm text-muted-foreground">
            {t("cluster.replication.loading")}
          </div>
        ) : tasks.length === 0 ? (
          <div className="rounded-lg border border-dashed p-5 text-sm text-muted-foreground">
            {t("cluster.replication.empty")}
          </div>
        ) : (
          <div className="overflow-hidden rounded-lg border">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t("cluster.replication.columns.source")}</TableHead>
                  <TableHead>{t("cluster.replication.columns.destination")}</TableHead>
                  <TableHead>{t("cluster.replication.columns.rule")}</TableHead>
                  <TableHead>{t("cluster.replication.columns.status")}</TableHead>
                  <TableHead>{t("cluster.replication.columns.attempts")}</TableHead>
                  <TableHead>{t("cluster.replication.columns.updatedAt")}</TableHead>
                  <TableHead className="text-right">
                    {t("cluster.replication.columns.action")}
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {tasks.map((task) => {
                  const normalizedStatus = task.status.toUpperCase()
                  const isFailed = normalizedStatus === "FAILED"
                  const retrying = retryingTaskId === task.taskId
                  return (
                    <TableRow key={task.taskId}>
                      <TableCell>
                        <div className="max-w-64 truncate font-medium">
                          {task.sourceBucket}/{task.key}
                        </div>
                        <div className="mt-0.5 flex flex-wrap items-center gap-1.5 font-mono text-[11px] text-muted-foreground">
                          <span>{task.versionId ?? "-"}</span>
                          {task.isDeleteMarker ? (
                            <Badge variant="destructive" className="px-1 py-0 text-[10px]">
                              {t("bucketDetail.versions.badges.deleteMarker")}
                            </Badge>
                          ) : null}
                        </div>
                      </TableCell>
                      <TableCell>
                        <div className="font-medium">{task.destinationBucket}</div>
                        {task.destinationEndpoint ? (
                          <div className="max-w-52 truncate font-mono text-[11px] text-muted-foreground">
                            {task.destinationEndpoint}
                          </div>
                        ) : null}
                      </TableCell>
                      <TableCell className="font-mono text-xs">{task.ruleId}</TableCell>
                      <TableCell>
                        <ReplicationStatusBadge status={task.status} />
                        {task.lastError ? (
                          <div
                            title={task.lastError}
                            className="mt-1 max-w-48 truncate font-mono text-[11px] text-destructive"
                          >
                            {task.lastError}
                          </div>
                        ) : null}
                      </TableCell>
                      <TableCell className="text-xs">
                        {task.attemptCount} / {task.maxAttempts}
                      </TableCell>
                      <TableCell className="text-xs text-muted-foreground">
                        {formatDateTime(task.updatedAt)}
                      </TableCell>
                      <TableCell className="text-right">
                        {isFailed ? (
                          <Button
                            size="sm"
                            variant="outline"
                            disabled={retrying}
                            onClick={() => void retryTask(task.taskId)}
                          >
                            <RotateCwIcon className={retrying ? "animate-spin" : ""} />
                            {t("cluster.replication.actions.retry")}
                          </Button>
                        ) : (
                          <span className="text-xs text-muted-foreground">-</span>
                        )}
                      </TableCell>
                    </TableRow>
                  )
                })}
              </TableBody>
            </Table>
          </div>
        )}
      </div>
    </section>
  )
}

function ReplicationStatusBadge({ status }: { status: string }) {
  const { t } = useTranslation()
  const normalized = status.toLowerCase()
  const completed = normalized === "completed"
  const failed = normalized === "failed"

  return (
    <Badge
      variant="outline"
      className={cn(
        "rounded-full",
        completed &&
          "border-emerald-200 bg-emerald-50 text-emerald-700 dark:bg-emerald-950/30 dark:text-emerald-300",
        failed &&
          "border-amber-200 bg-amber-50 text-amber-700 dark:bg-amber-950/30 dark:text-amber-300",
        !completed &&
          !failed &&
          "border-sky-200 bg-sky-50 text-sky-700 dark:bg-sky-950/30 dark:text-sky-300"
      )}
    >
      {t(`cluster.replication.statuses.${normalized}`, { defaultValue: status })}
    </Badge>
  )
}
