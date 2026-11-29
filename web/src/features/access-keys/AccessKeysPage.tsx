import { useCallback, useEffect, useState } from "react"
import {
  BanIcon,
  CheckCircle2Icon,
  FileJsonIcon,
  KeyRoundIcon,
  PlusIcon,
  RotateCwIcon,
  Trash2Icon,
} from "lucide-react"
import { toast } from "sonner"

import { AccessKeyDialog } from "@/components/domain/AccessKeyDialog"
import { PolicyEditor } from "@/components/domain/PolicyEditor"
import { PageHeader } from "@/components/layout/PageHeader"
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Checkbox } from "@/components/ui/checkbox"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import { Input } from "@/components/ui/input"
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import { api, type AccessKeyInfo, type AccessKeySecretResult } from "@/lib/api-client"
import { formatDateTime } from "@/lib/formatters"
import { useTranslation } from "@/i18n"

export function AccessKeysPage() {
  const { t } = useTranslation()
  const [keys, setKeys] = useState<AccessKeyInfo[]>([])
  const [accessKey, setAccessKey] = useState("")
  const [created, setCreated] = useState<AccessKeySecretResult | null>(null)
  const [dialogOpen, setDialogOpen] = useState(false)
  const [dialogContext, setDialogContext] = useState<"created" | "rotated">("created")
  const [creating, setCreating] = useState(false)
  const [deleteTarget, setDeleteTarget] = useState<string | null>(null)
  const [rotateTarget, setRotateTarget] = useState<string | null>(null)
  const [disableOldKey, setDisableOldKey] = useState(true)
  const [rotating, setRotating] = useState(false)
  const [policyTarget, setPolicyTarget] = useState<string | null>(null)
  const [policyValue, setPolicyValue] = useState("")
  const [policyLoading, setPolicyLoading] = useState(false)
  const [loading, setLoading] = useState(false)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      setKeys(await api.accessKeys())
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.loadFailed"))
    } finally {
      setLoading(false)
    }
  }, [t])

  useEffect(() => {
    void load()
  }, [load])

  const create = async () => {
    setCreating(true)
    try {
      const result = await api.createAccessKey(accessKey || undefined)
      setCreated(result)
      setDialogContext("created")
      setDialogOpen(true)
      setAccessKey("")
      await load()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.createFailed"))
    } finally {
      setCreating(false)
    }
  }

  const openRotateDialog = (key: string) => {
    setRotateTarget(key)
    setDisableOldKey(true)
  }

  const rotate = async () => {
    if (!rotateTarget) {
      return
    }

    setRotating(true)
    try {
      const result = await api.rotateAccessKey(rotateTarget, disableOldKey)
      setRotateTarget(null)
      setCreated(result.newKey)
      setDialogContext("rotated")
      setDialogOpen(true)
      toast.success(t("accessKeys.toast.rotated"))
      await load()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.rotateFailed"))
    } finally {
      setRotating(false)
    }
  }

  const remove = async () => {
    if (!deleteTarget) {
      return
    }

    try {
      await api.deleteAccessKey(deleteTarget)
      toast.success(t("accessKeys.toast.deleted"))
      setDeleteTarget(null)
      await load()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.deleteFailed"))
    }
  }

  const toggleEnabled = async (key: AccessKeyInfo) => {
    try {
      await api.setAccessKeyEnabled(key.accessKey, !key.enabled)
      toast.success(
        key.enabled ? t("accessKeys.toast.disabled") : t("accessKeys.toast.enabled")
      )
      await load()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.statusFailed"))
    }
  }

  const openPolicyEditor = async (key: string) => {
    setPolicyTarget(key)
    setPolicyLoading(true)
    setPolicyValue("")
    try {
      const result = await api.getAccessKeyPolicy(key)
      setPolicyValue(result.policy)
    } catch {
      setPolicyValue(
        JSON.stringify(
          {
            Version: "2012-10-17",
            Statement: [],
          },
          null,
          2
        )
      )
    } finally {
      setPolicyLoading(false)
    }
  }

  const savePolicy = async () => {
    if (!policyTarget) {
      return
    }

    try {
      await api.putAccessKeyPolicy(policyTarget, policyValue)
      toast.success(t("accessKeys.toast.policySaved"))
      setPolicyTarget(null)
      await load()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.policySaveFailed"))
    }
  }

  const deletePolicy = async () => {
    if (!policyTarget) {
      return
    }

    try {
      await api.deleteAccessKeyPolicy(policyTarget)
      toast.success(t("accessKeys.toast.policyDeleted"))
      setPolicyTarget(null)
      await load()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("accessKeys.errors.policyDeleteFailed"))
    }
  }

  return (
    <>
      <PageHeader
        eyebrow={t("accessKeys.page.eyebrow")}
        title={t("accessKeys.page.title")}
        description={t("accessKeys.page.description")}
      />
      <section className="mb-5 rounded-lg border bg-card p-4 text-card-foreground shadow-xs">
        <div className="flex flex-col gap-3 md:flex-row md:items-end">
          <label className="grid flex-1 gap-1.5 text-sm">
            {t("accessKeys.form.customAccessKeyLabel")}
            <Input
              placeholder={t("accessKeys.form.customAccessKeyPlaceholder")}
              value={accessKey}
              onChange={(event) => setAccessKey(event.target.value)}
            />
          </label>
          <Button onClick={create} disabled={creating}>
            <PlusIcon />
            {creating ? t("accessKeys.actions.creating") : t("accessKeys.actions.create")}
          </Button>
        </div>
      </section>
      <div className="rounded-lg border bg-card text-card-foreground shadow-xs">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t("accessKeys.table.columns.accessKey")}</TableHead>
              <TableHead>{t("accessKeys.table.columns.status")}</TableHead>
              <TableHead>{t("accessKeys.table.columns.policy")}</TableHead>
              <TableHead>{t("accessKeys.table.columns.createdAt")}</TableHead>
              <TableHead className="w-24" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {keys.map((key) => (
              <TableRow key={key.accessKey}>
                <TableCell className="font-mono text-xs">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="inline-flex items-center gap-2">
                      <KeyRoundIcon className="size-4 text-primary" />
                      {key.accessKey}
                    </span>
                    {key.userName ? (
                      <Badge variant="secondary" className="font-sans text-[10px]">
                        {key.userName}
                      </Badge>
                    ) : null}
                    {key.tenantId ? (
                      <Badge variant="outline" className="font-sans text-[10px]">
                        {key.tenantId}
                      </Badge>
                    ) : null}
                  </div>
                </TableCell>
                <TableCell>
                  <Badge variant={key.enabled ? "outline" : "destructive"}>
                    {key.enabled ? t("accessKeys.table.status.enabled") : t("accessKeys.table.status.disabled")}
                  </Badge>
                </TableCell>
                <TableCell>
                  <Badge variant={key.hasPolicy ? "default" : "outline"}>
                    {key.hasPolicy
                      ? t("accessKeys.table.policy.attached")
                      : t("accessKeys.table.policy.none")}
                  </Badge>
                </TableCell>
                <TableCell className="text-muted-foreground">{formatDateTime(key.createdAt)}</TableCell>
                <TableCell>
                  <div className="flex justify-end gap-1">
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      title={t("accessKeys.actions.rotate")}
                      onClick={() => openRotateDialog(key.accessKey)}
                    >
                      <RotateCwIcon />
                      <span className="sr-only">{t("accessKeys.actions.rotate")}</span>
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      title={
                        key.enabled
                          ? t("accessKeys.actions.disable")
                          : t("accessKeys.actions.enable")
                      }
                      onClick={() => void toggleEnabled(key)}
                    >
                      {key.enabled ? <BanIcon /> : <CheckCircle2Icon />}
                      <span className="sr-only">
                        {key.enabled
                          ? t("accessKeys.actions.disable")
                          : t("accessKeys.actions.enable")}
                      </span>
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      title={t("accessKeys.actions.editPolicy")}
                      onClick={() => void openPolicyEditor(key.accessKey)}
                    >
                      <FileJsonIcon />
                      <span className="sr-only">{t("accessKeys.actions.editPolicy")}</span>
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      title={t("common.actions.delete")}
                      onClick={() => setDeleteTarget(key.accessKey)}
                    >
                      <Trash2Icon />
                      <span className="sr-only">{t("common.actions.delete")}</span>
                    </Button>
                  </div>
                </TableCell>
              </TableRow>
            ))}
            {loading && keys.length === 0 ? (
              <TableRow>
                <TableCell colSpan={5} className="h-32 text-center text-muted-foreground">
                  {t("accessKeys.table.states.loading")}
                </TableCell>
              </TableRow>
            ) : null}
            {!loading && keys.length === 0 ? (
              <TableRow>
                <TableCell colSpan={5} className="h-32 text-center text-muted-foreground">
                  {t("accessKeys.table.states.empty")}
                </TableCell>
              </TableRow>
            ) : null}
          </TableBody>
        </Table>
      </div>
      <AccessKeyDialog
        created={created}
        open={dialogOpen}
        onOpenChange={setDialogOpen}
        title={
          dialogContext === "rotated"
            ? t("accessKeys.rotateDialog.resultTitle")
            : undefined
        }
        description={
          dialogContext === "rotated"
            ? t("accessKeys.rotateDialog.resultDescription")
            : undefined
        }
      />
      <Dialog open={rotateTarget !== null} onOpenChange={(open) => !open && setRotateTarget(null)}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <DialogTitle className="flex items-center gap-2">
              <RotateCwIcon className="size-4 text-primary" />
              {t("accessKeys.rotateDialog.title")}
            </DialogTitle>
            <DialogDescription>{t("accessKeys.rotateDialog.description")}</DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <div className="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm break-all">
              {rotateTarget}
            </div>
            <label className="flex cursor-pointer items-start gap-2.5 text-sm">
              <Checkbox
                checked={disableOldKey}
                onCheckedChange={(checked) => setDisableOldKey(checked === true)}
                className="mt-0.5"
              />
              <span className="grid gap-0.5 leading-snug">
                <span className="font-medium">{t("accessKeys.rotateDialog.disableOldKey")}</span>
                <span className="text-xs text-muted-foreground">
                  {t("accessKeys.rotateDialog.disableOldKeyHint")}
                </span>
              </span>
            </label>
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setRotateTarget(null)}>
              {t("common.actions.cancel")}
            </Button>
            <Button onClick={rotate} disabled={rotating}>
              <RotateCwIcon className={rotating ? "animate-spin" : ""} />
              {rotating ? t("accessKeys.actions.rotating") : t("accessKeys.actions.rotate")}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
      <Dialog open={policyTarget !== null} onOpenChange={(open) => !open && setPolicyTarget(null)}>
        <DialogContent className="max-w-3xl">
          <DialogHeader>
            <DialogTitle>{t("accessKeys.policyDialog.title")}</DialogTitle>
            <DialogDescription>
              {t("accessKeys.policyDialog.description", { accessKey: policyTarget ?? "" })}
            </DialogDescription>
          </DialogHeader>
          {policyLoading ? (
            <p className="text-sm text-muted-foreground">{t("accessKeys.table.states.loading")}</p>
          ) : (
            <PolicyEditor
              mode="accessKey"
              value={policyValue}
              onChange={setPolicyValue}
              onSave={savePolicy}
              onDelete={deletePolicy}
              compact
            />
          )}
        </DialogContent>
      </Dialog>
      <AlertDialog open={deleteTarget !== null} onOpenChange={(open) => !open && setDeleteTarget(null)}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{t("accessKeys.deleteDialog.title")}</AlertDialogTitle>
            <AlertDialogDescription>{t("accessKeys.deleteDialog.description")}</AlertDialogDescription>
          </AlertDialogHeader>
          <div className="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm break-all">
            {deleteTarget}
          </div>
          <AlertDialogFooter>
            <AlertDialogCancel>{t("common.actions.cancel")}</AlertDialogCancel>
            <AlertDialogAction variant="destructive" onClick={remove}>
              {t("common.actions.delete")}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </>
  )
}
