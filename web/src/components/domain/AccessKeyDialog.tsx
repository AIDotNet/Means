import { useEffect, useState } from "react"
import { CheckIcon, CopyIcon, KeyRoundIcon } from "lucide-react"
import { toast } from "sonner"

import { Button } from "@/components/ui/button"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import { Input } from "@/components/ui/input"
import type { AccessKeySecretResult } from "@/lib/api-client"
import { useTranslation } from "@/i18n"

type AccessKeyDialogProps = {
  created: AccessKeySecretResult | null
  open: boolean
  onOpenChange: (open: boolean) => void
  title?: string
  description?: string
}

export function AccessKeyDialog({
  created,
  open,
  onOpenChange,
  title,
  description,
}: AccessKeyDialogProps) {
  const { t } = useTranslation()
  const [copiedKey, setCopiedKey] = useState(false)
  const [copiedSecret, setCopiedSecret] = useState(false)

  useEffect(() => {
    if (open) {
      setCopiedKey(false)
      setCopiedSecret(false)
    }
  }, [created?.accessKey, open])

  const copyAccessKey = async () => {
    if (!created) {
      return
    }

    await navigator.clipboard.writeText(created.accessKey)
    setCopiedKey(true)
    toast.success(t("accessKeyDialog.toast.accessKeyCopied"))
  }

  const copySecret = async () => {
    if (!created) {
      return
    }

    await navigator.clipboard.writeText(created.secretKey)
    setCopiedSecret(true)
    toast.success(t("accessKeyDialog.toast.secretCopied"))
  }

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle className="flex items-center gap-2">
            <KeyRoundIcon className="size-4 text-primary" />
            {title ?? t("accessKeyDialog.title")}
          </DialogTitle>
          <DialogDescription>{description ?? t("accessKeyDialog.description")}</DialogDescription>
        </DialogHeader>
        {created ? (
          <div className="space-y-3">
            <div className="grid gap-1.5 text-sm">
              <span className="font-medium">{t("accessKeyDialog.labels.accessKey")}</span>
              <div className="flex gap-2">
                <Input readOnly value={created.accessKey} className="font-mono text-xs" />
                <Button type="button" variant="outline" size="sm" onClick={copyAccessKey}>
                  {copiedKey ? <CheckIcon /> : <CopyIcon />}
                  {copiedKey ? t("common.actions.copied") : t("common.actions.copy")}
                </Button>
              </div>
            </div>
            <div className="grid gap-1.5 text-sm">
              <span className="font-medium">{t("accessKeyDialog.labels.secretKey")}</span>
              <div className="flex gap-2">
                <Input readOnly value={created.secretKey} className="font-mono text-xs" />
                <Button type="button" variant="outline" size="sm" onClick={copySecret}>
                  {copiedSecret ? <CheckIcon /> : <CopyIcon />}
                  {copiedSecret ? t("common.actions.copied") : t("common.actions.copy")}
                </Button>
              </div>
            </div>
          </div>
        ) : null}
        <DialogFooter>
          <Button variant="outline" onClick={() => onOpenChange(false)}>
            {t("common.actions.close")}
          </Button>
          <Button onClick={copySecret} disabled={!created || copiedSecret}>
            {copiedSecret ? <CheckIcon /> : <CopyIcon />}
            {copiedSecret ? t("common.actions.copied") : t("accessKeyDialog.actions.copySecret")}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
