import { useCallback, useEffect, useState } from "react"
import { RefreshCwIcon, ShieldAlertIcon, ShieldCheckIcon } from "lucide-react"
import { toast } from "sonner"

import { AuditTimeline } from "@/components/domain/AuditTimeline"
import { PageHeader } from "@/components/layout/PageHeader"
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import {
  api,
  type AuditChainVerificationResult,
  type AuditEntry,
} from "@/lib/api-client"
import { formatNumber } from "@/lib/formatters"
import { useTranslation } from "@/i18n"

export function AuditPage() {
  const { t } = useTranslation()
  const [entries, setEntries] = useState<AuditEntry[]>([])
  const [loading, setLoading] = useState(false)
  const [verifying, setVerifying] = useState(false)
  const [verification, setVerification] = useState<AuditChainVerificationResult | null>(null)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      setEntries(await api.audit())
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("audit.errors.loadFailed"))
    } finally {
      setLoading(false)
    }
  }, [t])

  useEffect(() => {
    void load()
  }, [load])

  const verifyIntegrity = async () => {
    setVerifying(true)
    try {
      const result = await api.verifyAuditChain()
      setVerification(result)
      if (result.isValid) {
        toast.success(
          t("audit.verify.toastValid", {
            verified: result.verifiedEntries,
            total: result.totalEntries,
          })
        )
      } else {
        toast.error(t("audit.verify.toastInvalid"))
      }
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("audit.errors.verifyFailed"))
    } finally {
      setVerifying(false)
    }
  }

  return (
    <>
      <PageHeader
        eyebrow={t("audit.page.eyebrow")}
        title={t("audit.page.title")}
        description={t("audit.page.description")}
        actions={
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="default" onClick={verifyIntegrity} disabled={verifying}>
              <ShieldCheckIcon className={verifying ? "animate-pulse" : ""} />
              {verifying ? t("audit.verify.verifying") : t("audit.verify.action")}
            </Button>
            <Button variant="outline" onClick={load} disabled={loading}>
              <RefreshCwIcon className={loading ? "animate-spin" : ""} />
              {t("common.actions.refresh")}
            </Button>
          </div>
        }
      />

      {verification ? (
        <Alert
          variant={verification.isValid ? "default" : "destructive"}
          className={
            verification.isValid
              ? "mb-4 border-emerald-200 bg-emerald-50/70 text-emerald-950 dark:border-emerald-900/60 dark:bg-emerald-950/30 dark:text-emerald-100"
              : "mb-4 border-destructive/40 bg-destructive/10"
          }
        >
          {verification.isValid ? (
            <ShieldCheckIcon className="text-emerald-600 dark:text-emerald-400" />
          ) : (
            <ShieldAlertIcon />
          )}
          <AlertTitle className="flex flex-wrap items-center gap-2">
            <span>
              {verification.isValid
                ? t("audit.verify.bannerValidTitle")
                : t("audit.verify.bannerInvalidTitle")}
            </span>
            <Badge
              variant="outline"
              className={
                verification.isValid
                  ? "border-emerald-300 bg-white/70 text-emerald-800 dark:border-emerald-800 dark:bg-emerald-950/60 dark:text-emerald-200"
                  : "border-destructive/50"
              }
            >
              {t("audit.verify.countSummary", {
                verified: formatNumber(verification.verifiedEntries),
                total: formatNumber(verification.totalEntries),
              })}
            </Badge>
          </AlertTitle>
          <AlertDescription className="mt-1 space-y-1">
            {verification.isValid ? (
              <p>{t("audit.verify.bannerValidDescription")}</p>
            ) : (
              <p>
                {t("audit.verify.bannerInvalidDescription", {
                  sequence: verification.firstBrokenSequence ?? "-",
                  reason: verification.firstBrokenReason ?? "-",
                })}
              </p>
            )}
            {verification.latestEntryHash ? (
              <p className="font-mono text-xs opacity-80 break-all">
                {t("audit.verify.latestHash", { hash: verification.latestEntryHash })}
              </p>
            ) : null}
          </AlertDescription>
        </Alert>
      ) : null}

      <AuditTimeline entries={entries} />
    </>
  )
}
