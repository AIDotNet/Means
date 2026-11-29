import { useCallback, useEffect, useState, type ComponentType } from "react"
import {
  Building2Icon,
  FileJsonIcon,
  GaugeIcon,
  KeyRoundIcon,
  PencilIcon,
  PlusIcon,
  RefreshCwIcon,
  SaveIcon,
  ShieldIcon,
  Trash2Icon,
  UsersIcon,
} from "lucide-react"
import { toast } from "sonner"

import { AccessKeyDialog } from "@/components/domain/AccessKeyDialog"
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
import { Progress } from "@/components/ui/progress"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import { Separator } from "@/components/ui/separator"
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import { Textarea } from "@/components/ui/textarea"
import { useTranslation } from "@/i18n"
import {
  api,
  type AccessKeySecretResult,
  type ConsoleUserRole,
  type IamPolicy,
  type IamRole,
  type IamTenant,
  type IamUser,
  type QuotaMode,
  type TenantQuotaResponse,
} from "@/lib/api-client"
import { formatBytes, formatDateTime, formatNumber } from "@/lib/formatters"
import { cn } from "@/lib/utils"

type IamTab = "users" | "roles" | "policies" | "tenants"
type ByteUnit = "B" | "MiB" | "GiB"

const NONE_VALUE = "__none__"

const DEFAULT_ASSUME_ROLE_POLICY = JSON.stringify(
  {
    Version: "2012-10-17",
    Statement: [
      {
        Effect: "Allow",
        Principal: { AWS: "*" },
        Action: "sts:AssumeRole",
      },
    ],
  },
  null,
  2
)

const DEFAULT_IAM_POLICY = JSON.stringify(
  {
    Version: "2012-10-17",
    Statement: [
      {
        Effect: "Allow",
        Action: ["s3:GetObject", "s3:ListBucket"],
        Resource: ["arn:aws:s3:::*", "arn:aws:s3:::*/*"],
      },
    ],
  },
  null,
  2
)

export function IamPage() {
  const { t } = useTranslation()
  const [activeTab, setActiveTab] = useState<IamTab>("users")
  const [users, setUsers] = useState<IamUser[]>([])
  const [roles, setRoles] = useState<IamRole[]>([])
  const [policies, setPolicies] = useState<IamPolicy[]>([])
  const [tenants, setTenants] = useState<IamTenant[]>([])
  const [loading, setLoading] = useState(false)

  // One-time access key dialog for user key creation
  const [createdKey, setCreatedKey] = useState<AccessKeySecretResult | null>(null)
  const [keyDialogOpen, setKeyDialogOpen] = useState(false)

  // Create user dialog
  const [createUserOpen, setCreateUserOpen] = useState(false)
  const [newUserName, setNewUserName] = useState("")
  const [newUserTenant, setNewUserTenant] = useState(NONE_VALUE)
  const [newUserPolicies, setNewUserPolicies] = useState<string[]>([])
  const [newUserConsoleRole, setNewUserConsoleRole] = useState<string>(NONE_VALUE)
  const [newUserPassword, setNewUserPassword] = useState("")
  const [savingUser, setSavingUser] = useState(false)
  const [deleteUserTarget, setDeleteUserTarget] = useState<string | null>(null)

  // Create role dialog
  const [createRoleOpen, setCreateRoleOpen] = useState(false)
  const [newRoleName, setNewRoleName] = useState("")
  const [newRoleTenant, setNewRoleTenant] = useState(NONE_VALUE)
  const [newRolePolicies, setNewRolePolicies] = useState<string[]>([])
  const [newRoleDuration, setNewRoleDuration] = useState("3600")
  const [newRoleTrustJson, setNewRoleTrustJson] = useState(DEFAULT_ASSUME_ROLE_POLICY)
  const [savingRole, setSavingRole] = useState(false)
  const [deleteRoleTarget, setDeleteRoleTarget] = useState<string | null>(null)

  // Create/edit policy dialog
  const [policyDialogOpen, setPolicyDialogOpen] = useState(false)
  const [editingPolicy, setEditingPolicy] = useState(false)
  const [policyName, setPolicyName] = useState("")
  const [policyTenant, setPolicyTenant] = useState(NONE_VALUE)
  const [policyDescription, setPolicyDescription] = useState("")
  const [policyJson, setPolicyJson] = useState(DEFAULT_IAM_POLICY)
  const [savingPolicy, setSavingPolicy] = useState(false)
  const [deletePolicyTarget, setDeletePolicyTarget] = useState<string | null>(null)

  // Tenants & Quotas
  const [createTenantOpen, setCreateTenantOpen] = useState(false)
  const [newTenantId, setNewTenantId] = useState("")
  const [newTenantName, setNewTenantName] = useState("")
  const [newTenantDescription, setNewTenantDescription] = useState("")
  const [savingTenant, setSavingTenant] = useState(false)
  const [deleteTenantTarget, setDeleteTenantTarget] = useState<string | null>(null)

  const [quotaTenantId, setQuotaTenantId] = useState<string | null>(null)
  const [quotaData, setQuotaData] = useState<TenantQuotaResponse | null>(null)
  const [quotaLoading, setQuotaLoading] = useState(false)
  const [quotaSaving, setQuotaSaving] = useState(false)
  const [quotaMode, setQuotaMode] = useState<QuotaMode>("Hard")
  const [quotaMaxBytesInput, setQuotaMaxBytesInput] = useState("")
  const [quotaByteUnit, setQuotaByteUnit] = useState<ByteUnit>("GiB")
  const [quotaMaxObjectsInput, setQuotaMaxObjectsInput] = useState("")

  const loadAll = useCallback(async () => {
    setLoading(true)
    try {
      const [nextUsers, nextRoles, nextPolicies, nextTenants] = await Promise.all([
        api.iamUsers(),
        api.iamRoles(),
        api.iamPolicies(),
        api.iamTenants(),
      ])
      setUsers(nextUsers)
      setRoles(nextRoles)
      setPolicies(nextPolicies)
      setTenants(nextTenants)
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.errors.loadFailed"))
    } finally {
      setLoading(false)
    }
  }, [t])

  useEffect(() => {
    void loadAll()
  }, [loadAll])

  const tabs: Array<{
    id: IamTab
    label: string
    count: number
    icon: ComponentType<{ className?: string }>
  }> = [
    { id: "users", label: t("iam.tabs.users"), count: users.length, icon: UsersIcon },
    { id: "roles", label: t("iam.tabs.roles"), count: roles.length, icon: ShieldIcon },
    { id: "policies", label: t("iam.tabs.policies"), count: policies.length, icon: FileJsonIcon },
    { id: "tenants", label: t("iam.tabs.tenants"), count: tenants.length, icon: Building2Icon },
  ]

  // --- Users handlers ---
  const openCreateUser = () => {
    setNewUserName("")
    setNewUserTenant(NONE_VALUE)
    setNewUserPolicies([])
    setNewUserConsoleRole(NONE_VALUE)
    setNewUserPassword("")
    setCreateUserOpen(true)
  }

  const togglePolicySelection = (
    name: string,
    selected: string[],
    setter: (next: string[]) => void
  ) => {
    if (selected.includes(name)) {
      setter(selected.filter((item) => item !== name))
    } else {
      setter([...selected, name])
    }
  }

  const createUser = async () => {
    const trimmed = newUserName.trim()
    if (!trimmed) {
      toast.error(t("iam.users.errors.nameRequired"))
      return
    }
    if (newUserConsoleRole !== NONE_VALUE && !newUserPassword.trim()) {
      toast.error(t("iam.users.errors.passwordRequired"))
      return
    }

    setSavingUser(true)
    try {
      await api.createIamUser({
        userName: trimmed,
        tenantId: newUserTenant === NONE_VALUE ? null : newUserTenant,
        attachedPolicies: newUserPolicies,
        consoleRole:
          newUserConsoleRole === NONE_VALUE ? null : (newUserConsoleRole as ConsoleUserRole),
        consolePassword:
          newUserConsoleRole === NONE_VALUE ? null : newUserPassword,
      })
      toast.success(t("iam.users.toast.created"))
      setCreateUserOpen(false)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.users.errors.createFailed"))
    } finally {
      setSavingUser(false)
    }
  }

  const createUserAccessKey = async (userName: string) => {
    try {
      const result = await api.createIamUserAccessKey(userName)
      setCreatedKey(result)
      setKeyDialogOpen(true)
      toast.success(t("iam.users.toast.keyCreated", { userName }))
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.users.errors.createKeyFailed"))
    }
  }

  const deleteUser = async () => {
    if (!deleteUserTarget) {
      return
    }
    try {
      await api.deleteIamUser(deleteUserTarget)
      toast.success(t("iam.users.toast.deleted"))
      setDeleteUserTarget(null)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.users.errors.deleteFailed"))
    }
  }

  // --- Roles handlers ---
  const openCreateRole = () => {
    setNewRoleName("")
    setNewRoleTenant(NONE_VALUE)
    setNewRolePolicies([])
    setNewRoleDuration("3600")
    setNewRoleTrustJson(DEFAULT_ASSUME_ROLE_POLICY)
    setCreateRoleOpen(true)
  }

  const createRole = async () => {
    const trimmed = newRoleName.trim()
    if (!trimmed) {
      toast.error(t("iam.roles.errors.nameRequired"))
      return
    }
    try {
      JSON.parse(newRoleTrustJson)
    } catch {
      toast.error(t("iam.roles.errors.invalidTrustJson"))
      return
    }

    const duration = Number.parseInt(newRoleDuration, 10)
    if (!Number.isFinite(duration) || duration < 900 || duration > 43200) {
      toast.error(t("iam.roles.errors.invalidDuration"))
      return
    }

    setSavingRole(true)
    try {
      await api.createIamRole({
        roleName: trimmed,
        tenantId: newRoleTenant === NONE_VALUE ? null : newRoleTenant,
        assumeRolePolicyJson: newRoleTrustJson,
        attachedPolicies: newRolePolicies,
        maxSessionDurationSeconds: duration,
      })
      toast.success(t("iam.roles.toast.created"))
      setCreateRoleOpen(false)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.roles.errors.createFailed"))
    } finally {
      setSavingRole(false)
    }
  }

  const deleteRole = async () => {
    if (!deleteRoleTarget) {
      return
    }
    try {
      await api.deleteIamRole(deleteRoleTarget)
      toast.success(t("iam.roles.toast.deleted"))
      setDeleteRoleTarget(null)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.roles.errors.deleteFailed"))
    }
  }

  // --- Policies handlers ---
  const openCreatePolicy = () => {
    setEditingPolicy(false)
    setPolicyName("")
    setPolicyTenant(NONE_VALUE)
    setPolicyDescription("")
    setPolicyJson(DEFAULT_IAM_POLICY)
    setPolicyDialogOpen(true)
  }

  const openEditPolicy = (policy: IamPolicy) => {
    setEditingPolicy(true)
    setPolicyName(policy.policyName)
    setPolicyTenant(policy.tenantId ?? NONE_VALUE)
    setPolicyDescription(policy.description ?? "")
    try {
      setPolicyJson(JSON.stringify(JSON.parse(policy.policyJson), null, 2))
    } catch {
      setPolicyJson(policy.policyJson)
    }
    setPolicyDialogOpen(true)
  }

  const formatJsonText = (raw: string, setter: (value: string) => void) => {
    try {
      setter(JSON.stringify(JSON.parse(raw), null, 2))
    } catch {
      toast.error(t("policyEditor.errors.invalidForFormat"))
    }
  }

  const savePolicy = async () => {
    const trimmed = policyName.trim()
    if (!trimmed) {
      toast.error(t("iam.policies.errors.nameRequired"))
      return
    }
    try {
      JSON.parse(policyJson)
    } catch {
      toast.error(t("policyEditor.errors.invalidForSave"))
      return
    }

    setSavingPolicy(true)
    try {
      await api.putIamPolicy(trimmed, {
        policyJson,
        tenantId: policyTenant === NONE_VALUE ? null : policyTenant,
        description: policyDescription.trim() || null,
      })
      toast.success(t("iam.policies.toast.saved"))
      setPolicyDialogOpen(false)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.policies.errors.saveFailed"))
    } finally {
      setSavingPolicy(false)
    }
  }

  const deletePolicy = async () => {
    if (!deletePolicyTarget) {
      return
    }
    try {
      await api.deleteIamPolicy(deletePolicyTarget)
      toast.success(t("iam.policies.toast.deleted"))
      setDeletePolicyTarget(null)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.policies.errors.deleteFailed"))
    }
  }

  // --- Tenants & Quotas handlers ---
  const openCreateTenant = () => {
    setNewTenantId("")
    setNewTenantName("")
    setNewTenantDescription("")
    setCreateTenantOpen(true)
  }

  const createTenant = async () => {
    const trimmedId = newTenantId.trim()
    const trimmedName = newTenantName.trim()
    if (!trimmedId || !trimmedName) {
      toast.error(t("iam.tenants.errors.fieldsRequired"))
      return
    }

    setSavingTenant(true)
    try {
      await api.createIamTenant({
        tenantId: trimmedId,
        name: trimmedName,
        description: newTenantDescription.trim() || null,
      })
      toast.success(t("iam.tenants.toast.created"))
      setCreateTenantOpen(false)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.tenants.errors.createFailed"))
    } finally {
      setSavingTenant(false)
    }
  }

  const deleteTenant = async () => {
    if (!deleteTenantTarget) {
      return
    }
    try {
      await api.deleteIamTenant(deleteTenantTarget)
      toast.success(t("iam.tenants.toast.deleted"))
      setDeleteTenantTarget(null)
      await loadAll()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.tenants.errors.deleteFailed"))
    }
  }

  const openTenantQuota = async (tenantId: string) => {
    setQuotaTenantId(tenantId)
    setQuotaLoading(true)
    setQuotaData(null)
    try {
      const result = await api.tenantQuota(tenantId)
      applyQuotaState(result)
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.quotas.errors.loadFailed"))
    } finally {
      setQuotaLoading(false)
    }
  }

  const applyQuotaState = (result: TenantQuotaResponse) => {
    setQuotaData(result)
    const q = result.quota
    setQuotaMode(q?.mode === "Soft" ? "Soft" : "Hard")
    if (q?.maxBytes !== null && q?.maxBytes !== undefined) {
      const { value, unit } = decomposeBytes(q.maxBytes)
      setQuotaMaxBytesInput(String(value))
      setQuotaByteUnit(unit)
    } else {
      setQuotaMaxBytesInput("")
      setQuotaByteUnit("GiB")
    }
    setQuotaMaxObjectsInput(
      q?.maxObjects !== null && q?.maxObjects !== undefined ? String(q.maxObjects) : ""
    )
  }

  const saveTenantQuota = async () => {
    if (!quotaTenantId) {
      return
    }
    const maxBytes = parseQuotaBytes(quotaMaxBytesInput, quotaByteUnit)
    if (maxBytes === "invalid") {
      toast.error(t("iam.quotas.errors.invalidBytes"))
      return
    }
    const maxObjects = parseQuotaCount(quotaMaxObjectsInput)
    if (maxObjects === "invalid") {
      toast.error(t("iam.quotas.errors.invalidObjects"))
      return
    }
    if (maxBytes === null && maxObjects === null) {
      toast.error(t("iam.quotas.errors.atLeastOneLimit"))
      return
    }

    setQuotaSaving(true)
    try {
      const saved = await api.putTenantQuota(quotaTenantId, {
        maxBytes,
        maxObjects,
        mode: quotaMode,
      })
      applyQuotaState(saved)
      toast.success(t("iam.quotas.toast.saved"))
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.quotas.errors.saveFailed"))
    } finally {
      setQuotaSaving(false)
    }
  }

  const removeTenantQuota = async () => {
    if (!quotaTenantId) {
      return
    }
    setQuotaSaving(true)
    try {
      await api.deleteTenantQuota(quotaTenantId)
      const next = await api.tenantQuota(quotaTenantId)
      applyQuotaState(next)
      toast.success(t("iam.quotas.toast.deleted"))
    } catch (error) {
      toast.error(error instanceof Error ? error.message : t("iam.quotas.errors.deleteFailed"))
    } finally {
      setQuotaSaving(false)
    }
  }

  return (
    <>
      <PageHeader
        eyebrow={t("iam.page.eyebrow")}
        title={t("iam.page.title")}
        description={t("iam.page.description")}
        actions={
          <Button variant="outline" onClick={loadAll} disabled={loading}>
            <RefreshCwIcon className={loading ? "animate-spin" : ""} />
            {t("common.actions.refresh")}
          </Button>
        }
      />

      <div className="space-y-4">
        <div className="flex flex-wrap gap-1 rounded-lg border bg-card p-1 shadow-xs">
          {tabs.map((tab) => {
            const Icon = tab.icon
            const active = activeTab === tab.id
            return (
              <Button
                key={tab.id}
                variant={active ? "secondary" : "ghost"}
                size="sm"
                className={cn("justify-start gap-2", active && "shadow-xs")}
                onClick={() => setActiveTab(tab.id)}
              >
                <Icon />
                <span>{tab.label}</span>
                <Badge variant="outline" className="ml-0.5 px-1.5 py-0 text-[10px]">
                  {tab.count}
                </Badge>
              </Button>
            )
          })}
        </div>

        {activeTab === "users" ? (
          <section className="overflow-hidden rounded-lg border bg-card text-card-foreground shadow-xs">
            <div className="flex flex-col gap-3 border-b p-4 sm:flex-row sm:items-center sm:justify-between">
              <div>
                <h2 className="text-base font-semibold">{t("iam.users.title")}</h2>
                <p className="text-sm text-muted-foreground">{t("iam.users.description")}</p>
              </div>
              <Button onClick={openCreateUser}>
                <PlusIcon />
                {t("iam.users.actions.create")}
              </Button>
            </div>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t("iam.users.columns.user")}</TableHead>
                  <TableHead>{t("iam.users.columns.tenant")}</TableHead>
                  <TableHead>{t("iam.users.columns.consoleRole")}</TableHead>
                  <TableHead>{t("iam.users.columns.policies")}</TableHead>
                  <TableHead>{t("iam.users.columns.accessKeys")}</TableHead>
                  <TableHead>{t("iam.users.columns.createdAt")}</TableHead>
                  <TableHead className="w-28" />
                </TableRow>
              </TableHeader>
              <TableBody>
                {users.map((user) => (
                  <TableRow key={user.userName}>
                    <TableCell>
                      <div className="font-medium">{user.userName}</div>
                      <div className="font-mono text-[11px] text-muted-foreground">{user.arn}</div>
                    </TableCell>
                    <TableCell>
                      <Badge variant="outline">
                        {user.tenantId ?? t("iam.common.global")}
                      </Badge>
                    </TableCell>
                    <TableCell>
                      {user.consoleRole ? (
                        <Badge variant="secondary">
                          {t(`appShell.roles.${user.consoleRole.toLowerCase()}`, {
                            defaultValue: user.consoleRole,
                          })}
                        </Badge>
                      ) : (
                        <span className="text-xs text-muted-foreground">-</span>
                      )}
                    </TableCell>
                    <TableCell>
                      <div className="flex flex-wrap gap-1">
                        {user.attachedPolicies.length > 0 ? (
                          user.attachedPolicies.map((pol) => (
                            <Badge key={pol} variant="outline" className="font-mono text-[11px]">
                              {pol}
                            </Badge>
                          ))
                        ) : (
                          <span className="text-xs text-muted-foreground">-</span>
                        )}
                      </div>
                    </TableCell>
                    <TableCell>{formatNumber(user.accessKeys.length)}</TableCell>
                    <TableCell className="text-muted-foreground">
                      {formatDateTime(user.createdAt)}
                    </TableCell>
                    <TableCell>
                      <div className="flex justify-end gap-1">
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("iam.users.actions.createKey")}
                          onClick={() => void createUserAccessKey(user.userName)}
                        >
                          <KeyRoundIcon />
                          <span className="sr-only">{t("iam.users.actions.createKey")}</span>
                        </Button>
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("common.actions.delete")}
                          onClick={() => setDeleteUserTarget(user.userName)}
                        >
                          <Trash2Icon />
                          <span className="sr-only">{t("common.actions.delete")}</span>
                        </Button>
                      </div>
                    </TableCell>
                  </TableRow>
                ))}
                {!loading && users.length === 0 ? (
                  <TableRow>
                    <TableCell colSpan={7} className="h-32 text-center text-muted-foreground">
                      {t("iam.users.empty")}
                    </TableCell>
                  </TableRow>
                ) : null}
              </TableBody>
            </Table>
          </section>
        ) : null}

        {activeTab === "roles" ? (
          <section className="overflow-hidden rounded-lg border bg-card text-card-foreground shadow-xs">
            <div className="flex flex-col gap-3 border-b p-4 sm:flex-row sm:items-center sm:justify-between">
              <div>
                <h2 className="text-base font-semibold">{t("iam.roles.title")}</h2>
                <p className="text-sm text-muted-foreground">{t("iam.roles.description")}</p>
              </div>
              <Button onClick={openCreateRole}>
                <PlusIcon />
                {t("iam.roles.actions.create")}
              </Button>
            </div>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t("iam.roles.columns.role")}</TableHead>
                  <TableHead>{t("iam.roles.columns.tenant")}</TableHead>
                  <TableHead>{t("iam.roles.columns.policies")}</TableHead>
                  <TableHead>{t("iam.roles.columns.maxSession")}</TableHead>
                  <TableHead>{t("iam.roles.columns.createdAt")}</TableHead>
                  <TableHead className="w-20" />
                </TableRow>
              </TableHeader>
              <TableBody>
                {roles.map((role) => (
                  <TableRow key={role.roleName}>
                    <TableCell>
                      <div className="font-medium">{role.roleName}</div>
                      <div className="font-mono text-[11px] text-muted-foreground">{role.arn}</div>
                    </TableCell>
                    <TableCell>
                      <Badge variant="outline">
                        {role.tenantId ?? t("iam.common.global")}
                      </Badge>
                    </TableCell>
                    <TableCell>
                      <div className="flex flex-wrap gap-1">
                        {role.attachedPolicies && role.attachedPolicies.length > 0 ? (
                          role.attachedPolicies.map((pol) => (
                            <Badge key={pol} variant="outline" className="font-mono text-[11px]">
                              {pol}
                            </Badge>
                          ))
                        ) : (
                          <span className="text-xs text-muted-foreground">-</span>
                        )}
                      </div>
                    </TableCell>
                    <TableCell>
                      {t("iam.roles.sessionSeconds", { seconds: role.maxSessionDurationSeconds })}
                    </TableCell>
                    <TableCell className="text-muted-foreground">
                      {formatDateTime(role.createdAt)}
                    </TableCell>
                    <TableCell>
                      <div className="flex justify-end">
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("common.actions.delete")}
                          onClick={() => setDeleteRoleTarget(role.roleName)}
                        >
                          <Trash2Icon />
                          <span className="sr-only">{t("common.actions.delete")}</span>
                        </Button>
                      </div>
                    </TableCell>
                  </TableRow>
                ))}
                {!loading && roles.length === 0 ? (
                  <TableRow>
                    <TableCell colSpan={6} className="h-32 text-center text-muted-foreground">
                      {t("iam.roles.empty")}
                    </TableCell>
                  </TableRow>
                ) : null}
              </TableBody>
            </Table>
          </section>
        ) : null}

        {activeTab === "policies" ? (
          <section className="overflow-hidden rounded-lg border bg-card text-card-foreground shadow-xs">
            <div className="flex flex-col gap-3 border-b p-4 sm:flex-row sm:items-center sm:justify-between">
              <div>
                <h2 className="text-base font-semibold">{t("iam.policies.title")}</h2>
                <p className="text-sm text-muted-foreground">{t("iam.policies.description")}</p>
              </div>
              <Button onClick={openCreatePolicy}>
                <PlusIcon />
                {t("iam.policies.actions.create")}
              </Button>
            </div>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t("iam.policies.columns.policy")}</TableHead>
                  <TableHead>{t("iam.policies.columns.tenant")}</TableHead>
                  <TableHead>{t("iam.policies.columns.description")}</TableHead>
                  <TableHead>{t("iam.policies.columns.updatedAt")}</TableHead>
                  <TableHead className="w-24" />
                </TableRow>
              </TableHeader>
              <TableBody>
                {policies.map((pol) => (
                  <TableRow key={pol.policyName}>
                    <TableCell>
                      <div className="font-medium">{pol.policyName}</div>
                      <div className="font-mono text-[11px] text-muted-foreground">{pol.arn}</div>
                    </TableCell>
                    <TableCell>
                      <Badge variant="outline">
                        {pol.tenantId ?? t("iam.common.global")}
                      </Badge>
                    </TableCell>
                    <TableCell className="max-w-72 truncate text-sm text-muted-foreground">
                      {pol.description || "-"}
                    </TableCell>
                    <TableCell className="text-muted-foreground">
                      {formatDateTime(pol.updatedAt)}
                    </TableCell>
                    <TableCell>
                      <div className="flex justify-end gap-1">
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("iam.policies.actions.edit")}
                          onClick={() => openEditPolicy(pol)}
                        >
                          <PencilIcon />
                          <span className="sr-only">{t("iam.policies.actions.edit")}</span>
                        </Button>
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("common.actions.delete")}
                          onClick={() => setDeletePolicyTarget(pol.policyName)}
                        >
                          <Trash2Icon />
                          <span className="sr-only">{t("common.actions.delete")}</span>
                        </Button>
                      </div>
                    </TableCell>
                  </TableRow>
                ))}
                {!loading && policies.length === 0 ? (
                  <TableRow>
                    <TableCell colSpan={5} className="h-32 text-center text-muted-foreground">
                      {t("iam.policies.empty")}
                    </TableCell>
                  </TableRow>
                ) : null}
              </TableBody>
            </Table>
          </section>
        ) : null}

        {activeTab === "tenants" ? (
          <section className="overflow-hidden rounded-lg border bg-card text-card-foreground shadow-xs">
            <div className="flex flex-col gap-3 border-b p-4 sm:flex-row sm:items-center sm:justify-between">
              <div>
                <h2 className="text-base font-semibold">{t("iam.tenants.title")}</h2>
                <p className="text-sm text-muted-foreground">{t("iam.tenants.description")}</p>
              </div>
              <Button onClick={openCreateTenant}>
                <PlusIcon />
                {t("iam.tenants.actions.create")}
              </Button>
            </div>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t("iam.tenants.columns.tenantId")}</TableHead>
                  <TableHead>{t("iam.tenants.columns.name")}</TableHead>
                  <TableHead>{t("iam.tenants.columns.description")}</TableHead>
                  <TableHead>{t("iam.tenants.columns.status")}</TableHead>
                  <TableHead>{t("iam.tenants.columns.createdAt")}</TableHead>
                  <TableHead className="w-36" />
                </TableRow>
              </TableHeader>
              <TableBody>
                {tenants.map((tenant) => (
                  <TableRow key={tenant.tenantId}>
                    <TableCell className="font-mono text-xs font-medium">
                      {tenant.tenantId}
                    </TableCell>
                    <TableCell className="font-medium">{tenant.name}</TableCell>
                    <TableCell className="max-w-72 truncate text-sm text-muted-foreground">
                      {tenant.description || "-"}
                    </TableCell>
                    <TableCell>
                      <Badge variant={tenant.enabled ? "outline" : "destructive"}>
                        {tenant.enabled
                          ? t("accessKeys.table.status.enabled")
                          : t("accessKeys.table.status.disabled")}
                      </Badge>
                    </TableCell>
                    <TableCell className="text-muted-foreground">
                      {formatDateTime(tenant.createdAt)}
                    </TableCell>
                    <TableCell>
                      <div className="flex justify-end gap-1">
                        <Button
                          variant="outline"
                          size="sm"
                          onClick={() => void openTenantQuota(tenant.tenantId)}
                        >
                          <GaugeIcon />
                          {t("iam.tenants.actions.quota")}
                        </Button>
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("common.actions.delete")}
                          onClick={() => setDeleteTenantTarget(tenant.tenantId)}
                        >
                          <Trash2Icon />
                          <span className="sr-only">{t("common.actions.delete")}</span>
                        </Button>
                      </div>
                    </TableCell>
                  </TableRow>
                ))}
                {!loading && tenants.length === 0 ? (
                  <TableRow>
                    <TableCell colSpan={6} className="h-32 text-center text-muted-foreground">
                      {t("iam.tenants.empty")}
                    </TableCell>
                  </TableRow>
                ) : null}
              </TableBody>
            </Table>
          </section>
        ) : null}
      </div>

      {/* One-time secret dialog for IAM user access key */}
      <AccessKeyDialog
        created={createdKey}
        open={keyDialogOpen}
        onOpenChange={setKeyDialogOpen}
      />

      {/* Create User Dialog */}
      <Dialog open={createUserOpen} onOpenChange={setCreateUserOpen}>
        <DialogContent className="max-w-lg">
          <DialogHeader>
            <DialogTitle>{t("iam.users.createDialog.title")}</DialogTitle>
            <DialogDescription>{t("iam.users.createDialog.description")}</DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <label className="grid gap-1.5 text-sm">
              {t("iam.users.createDialog.userName")}
              <Input
                value={newUserName}
                onChange={(event) => setNewUserName(event.target.value)}
                placeholder={t("iam.users.createDialog.userNamePlaceholder")}
              />
            </label>
            <label className="grid gap-1.5 text-sm">
              {t("iam.users.createDialog.tenant")}
              <Select value={newUserTenant} onValueChange={setNewUserTenant}>
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={NONE_VALUE}>{t("iam.common.global")}</SelectItem>
                  {tenants.map((tenant) => (
                    <SelectItem key={tenant.tenantId} value={tenant.tenantId}>
                      {tenant.tenantId} ({tenant.name})
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </label>
            <div className="grid gap-1.5 text-sm">
              <span>{t("iam.users.createDialog.attachedPolicies")}</span>
              {policies.length === 0 ? (
                <div className="rounded-md border border-dashed p-3 text-xs text-muted-foreground">
                  {t("iam.common.noPoliciesAvailable")}
                </div>
              ) : (
                <div className="max-h-36 space-y-2 overflow-y-auto rounded-md border p-3">
                  {policies.map((pol) => (
                    <label
                      key={pol.policyName}
                      className="flex cursor-pointer items-center gap-2 text-sm"
                    >
                      <Checkbox
                        checked={newUserPolicies.includes(pol.policyName)}
                        onCheckedChange={() =>
                          togglePolicySelection(
                            pol.policyName,
                            newUserPolicies,
                            setNewUserPolicies
                          )
                        }
                      />
                      <span className="font-mono text-xs">{pol.policyName}</span>
                    </label>
                  ))}
                </div>
              )}
            </div>
            <Separator />
            <div className="grid gap-3 sm:grid-cols-2">
              <label className="grid gap-1.5 text-sm">
                {t("iam.users.createDialog.consoleRole")}
                <Select value={newUserConsoleRole} onValueChange={setNewUserConsoleRole}>
                  <SelectTrigger className="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value={NONE_VALUE}>{t("iam.users.createDialog.noConsoleAccess")}</SelectItem>
                    <SelectItem value="Admin">{t("appShell.roles.admin")}</SelectItem>
                    <SelectItem value="Operator">{t("appShell.roles.operator")}</SelectItem>
                    <SelectItem value="Auditor">{t("appShell.roles.auditor")}</SelectItem>
                    <SelectItem value="ReadOnly">{t("appShell.roles.readonly")}</SelectItem>
                  </SelectContent>
                </Select>
              </label>
              {newUserConsoleRole !== NONE_VALUE ? (
                <label className="grid gap-1.5 text-sm">
                  {t("iam.users.createDialog.consolePassword")}
                  <Input
                    type="password"
                    value={newUserPassword}
                    onChange={(event) => setNewUserPassword(event.target.value)}
                    placeholder={t("iam.users.createDialog.consolePasswordPlaceholder")}
                  />
                </label>
              ) : null}
            </div>
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setCreateUserOpen(false)}>
              {t("common.actions.cancel")}
            </Button>
            <Button onClick={createUser} disabled={savingUser}>
              {t("common.actions.create")}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      {/* Create Role Dialog */}
      <Dialog open={createRoleOpen} onOpenChange={setCreateRoleOpen}>
        <DialogContent className="max-w-2xl">
          <DialogHeader>
            <DialogTitle>{t("iam.roles.createDialog.title")}</DialogTitle>
            <DialogDescription>{t("iam.roles.createDialog.description")}</DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <div className="grid gap-3 sm:grid-cols-2">
              <label className="grid gap-1.5 text-sm">
                {t("iam.roles.createDialog.roleName")}
                <Input
                  value={newRoleName}
                  onChange={(event) => setNewRoleName(event.target.value)}
                  placeholder={t("iam.roles.createDialog.roleNamePlaceholder")}
                />
              </label>
              <label className="grid gap-1.5 text-sm">
                {t("iam.roles.createDialog.tenant")}
                <Select value={newRoleTenant} onValueChange={setNewRoleTenant}>
                  <SelectTrigger className="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value={NONE_VALUE}>{t("iam.common.global")}</SelectItem>
                    {tenants.map((tenant) => (
                      <SelectItem key={tenant.tenantId} value={tenant.tenantId}>
                        {tenant.tenantId} ({tenant.name})
                      </SelectItem>
                    ))}
                  </SelectContent>
                </Select>
              </label>
            </div>
            <label className="grid gap-1.5 text-sm">
              {t("iam.roles.createDialog.maxSessionDuration")}
              <Input
                type="number"
                min={900}
                max={43200}
                value={newRoleDuration}
                onChange={(event) => setNewRoleDuration(event.target.value)}
              />
            </label>
            <div className="grid gap-1.5 text-sm">
              <span>{t("iam.roles.createDialog.attachedPolicies")}</span>
              {policies.length === 0 ? (
                <div className="rounded-md border border-dashed p-3 text-xs text-muted-foreground">
                  {t("iam.common.noPoliciesAvailable")}
                </div>
              ) : (
                <div className="max-h-28 space-y-2 overflow-y-auto rounded-md border p-3">
                  {policies.map((pol) => (
                    <label
                      key={pol.policyName}
                      className="flex cursor-pointer items-center gap-2 text-sm"
                    >
                      <Checkbox
                        checked={newRolePolicies.includes(pol.policyName)}
                        onCheckedChange={() =>
                          togglePolicySelection(
                            pol.policyName,
                            newRolePolicies,
                            setNewRolePolicies
                          )
                        }
                      />
                      <span className="font-mono text-xs">{pol.policyName}</span>
                    </label>
                  ))}
                </div>
              )}
            </div>
            <div className="grid gap-1.5 text-sm">
              <div className="flex items-center justify-between">
                <span>{t("iam.roles.createDialog.assumeRolePolicy")}</span>
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  onClick={() => formatJsonText(newRoleTrustJson, setNewRoleTrustJson)}
                >
                  {t("policyEditor.actions.format")}
                </Button>
              </div>
              <Textarea
                value={newRoleTrustJson}
                onChange={(event) => setNewRoleTrustJson(event.target.value)}
                className="min-h-44 font-mono text-xs"
                spellCheck={false}
              />
            </div>
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setCreateRoleOpen(false)}>
              {t("common.actions.cancel")}
            </Button>
            <Button onClick={createRole} disabled={savingRole}>
              {t("common.actions.create")}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      {/* Create / Edit Policy Dialog */}
      <Dialog open={policyDialogOpen} onOpenChange={setPolicyDialogOpen}>
        <DialogContent className="max-w-2xl">
          <DialogHeader>
            <DialogTitle>
              {editingPolicy
                ? t("iam.policies.dialog.editTitle")
                : t("iam.policies.dialog.createTitle")}
            </DialogTitle>
            <DialogDescription>{t("iam.policies.dialog.description")}</DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <div className="grid gap-3 sm:grid-cols-2">
              <label className="grid gap-1.5 text-sm">
                {t("iam.policies.dialog.policyName")}
                <Input
                  value={policyName}
                  disabled={editingPolicy}
                  onChange={(event) => setPolicyName(event.target.value)}
                  placeholder={t("iam.policies.dialog.policyNamePlaceholder")}
                />
              </label>
              <label className="grid gap-1.5 text-sm">
                {t("iam.policies.dialog.tenant")}
                <Select value={policyTenant} onValueChange={setPolicyTenant}>
                  <SelectTrigger className="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value={NONE_VALUE}>{t("iam.common.global")}</SelectItem>
                    {tenants.map((tenant) => (
                      <SelectItem key={tenant.tenantId} value={tenant.tenantId}>
                        {tenant.tenantId} ({tenant.name})
                      </SelectItem>
                    ))}
                  </SelectContent>
                </Select>
              </label>
            </div>
            <label className="grid gap-1.5 text-sm">
              {t("iam.policies.dialog.descriptionField")}
              <Input
                value={policyDescription}
                onChange={(event) => setPolicyDescription(event.target.value)}
                placeholder={t("iam.policies.dialog.descriptionPlaceholder")}
              />
            </label>
            <div className="grid gap-1.5 text-sm">
              <div className="flex items-center justify-between">
                <span>{t("iam.policies.dialog.document")}</span>
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  onClick={() => formatJsonText(policyJson, setPolicyJson)}
                >
                  {t("policyEditor.actions.format")}
                </Button>
              </div>
              <Textarea
                value={policyJson}
                onChange={(event) => setPolicyJson(event.target.value)}
                className="min-h-56 font-mono text-xs"
                spellCheck={false}
              />
            </div>
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setPolicyDialogOpen(false)}>
              {t("common.actions.cancel")}
            </Button>
            <Button onClick={savePolicy} disabled={savingPolicy}>
              <SaveIcon />
              {t("common.actions.save")}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      {/* Create Tenant Dialog */}
      <Dialog open={createTenantOpen} onOpenChange={setCreateTenantOpen}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <DialogTitle>{t("iam.tenants.createDialog.title")}</DialogTitle>
            <DialogDescription>{t("iam.tenants.createDialog.description")}</DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <label className="grid gap-1.5 text-sm">
              {t("iam.tenants.createDialog.tenantId")}
              <Input
                value={newTenantId}
                onChange={(event) => setNewTenantId(event.target.value)}
                placeholder={t("iam.tenants.createDialog.tenantIdPlaceholder")}
              />
            </label>
            <label className="grid gap-1.5 text-sm">
              {t("iam.tenants.createDialog.name")}
              <Input
                value={newTenantName}
                onChange={(event) => setNewTenantName(event.target.value)}
                placeholder={t("iam.tenants.createDialog.namePlaceholder")}
              />
            </label>
            <label className="grid gap-1.5 text-sm">
              {t("iam.tenants.createDialog.descriptionField")}
              <Input
                value={newTenantDescription}
                onChange={(event) => setNewTenantDescription(event.target.value)}
                placeholder={t("iam.tenants.createDialog.descriptionPlaceholder")}
              />
            </label>
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setCreateTenantOpen(false)}>
              {t("common.actions.cancel")}
            </Button>
            <Button onClick={createTenant} disabled={savingTenant}>
              {t("common.actions.create")}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      {/* Tenant Quota Dialog */}
      <Dialog open={quotaTenantId !== null} onOpenChange={(open) => !open && setQuotaTenantId(null)}>
        <DialogContent className="max-w-lg">
          <DialogHeader>
            <DialogTitle className="flex items-center gap-2">
              <GaugeIcon className="size-4 text-primary" />
              {t("iam.quotas.dialog.title")}
            </DialogTitle>
            <DialogDescription>
              {t("iam.quotas.dialog.description", { tenantId: quotaTenantId ?? "" })}
            </DialogDescription>
          </DialogHeader>
          {quotaLoading ? (
            <p className="py-6 text-center text-sm text-muted-foreground">
              {t("accessKeys.table.states.loading")}
            </p>
          ) : (
            <div className="space-y-4">
              {quotaData ? (
                <div className="space-y-3 rounded-lg border bg-muted/30 p-3">
                  <div>
                    <div className="flex items-center justify-between text-xs">
                      <span className="font-medium">{t("iam.quotas.usage.storage")}</span>
                      <span className="text-muted-foreground">
                        {formatBytes(quotaData.usage.usedBytes)}
                        {quotaData.quota?.maxBytes
                          ? ` / ${formatBytes(quotaData.quota.maxBytes)}`
                          : ` (${t("iam.quotas.unlimited")})`}
                      </span>
                    </div>
                    {quotaData.quota?.maxBytes ? (
                      <Progress
                        value={Math.min(
                          100,
                          (quotaData.usage.usedBytes / quotaData.quota.maxBytes) * 100
                        )}
                        className="mt-1.5 h-2"
                      />
                    ) : null}
                  </div>
                  <div>
                    <div className="flex items-center justify-between text-xs">
                      <span className="font-medium">{t("iam.quotas.usage.objects")}</span>
                      <span className="text-muted-foreground">
                        {formatNumber(quotaData.usage.usedObjects)}
                        {quotaData.quota?.maxObjects
                          ? ` / ${formatNumber(quotaData.quota.maxObjects)}`
                          : ` (${t("iam.quotas.unlimited")})`}
                      </span>
                    </div>
                    {quotaData.quota?.maxObjects ? (
                      <Progress
                        value={Math.min(
                          100,
                          (quotaData.usage.usedObjects / quotaData.quota.maxObjects) * 100
                        )}
                        className="mt-1.5 h-2"
                      />
                    ) : null}
                  </div>
                </div>
              ) : null}

              <label className="grid gap-1.5 text-sm">
                {t("iam.quotas.fields.mode")}
                <Select value={quotaMode} onValueChange={(v) => setQuotaMode(v as QuotaMode)}>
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
                    value={quotaMaxBytesInput}
                    onChange={(event) => setQuotaMaxBytesInput(event.target.value)}
                    placeholder={t("iam.quotas.unlimited")}
                  />
                  <Select
                    value={quotaByteUnit}
                    onValueChange={(v) => setQuotaByteUnit(v as ByteUnit)}
                  >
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
                  value={quotaMaxObjectsInput}
                  onChange={(event) => setQuotaMaxObjectsInput(event.target.value)}
                  placeholder={t("iam.quotas.unlimited")}
                />
              </label>
            </div>
          )}
          <DialogFooter className="flex-wrap gap-2">
            {quotaData?.quota ? (
              <Button
                variant="destructive"
                onClick={removeTenantQuota}
                disabled={quotaSaving || quotaLoading}
                className="mr-auto"
              >
                <Trash2Icon />
                {t("iam.quotas.actions.remove")}
              </Button>
            ) : null}
            <Button variant="outline" onClick={() => setQuotaTenantId(null)}>
              {t("common.actions.close")}
            </Button>
            <Button onClick={saveTenantQuota} disabled={quotaSaving || quotaLoading}>
              <SaveIcon />
              {t("common.actions.save")}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      {/* Delete Confirmations */}
      <AlertDialog
        open={deleteUserTarget !== null}
        onOpenChange={(open) => !open && setDeleteUserTarget(null)}
      >
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{t("iam.users.deleteDialog.title")}</AlertDialogTitle>
            <AlertDialogDescription>{t("iam.users.deleteDialog.description")}</AlertDialogDescription>
          </AlertDialogHeader>
          <div className="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm">
            {deleteUserTarget}
          </div>
          <AlertDialogFooter>
            <AlertDialogCancel>{t("common.actions.cancel")}</AlertDialogCancel>
            <AlertDialogAction variant="destructive" onClick={deleteUser}>
              {t("common.actions.delete")}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog
        open={deleteRoleTarget !== null}
        onOpenChange={(open) => !open && setDeleteRoleTarget(null)}
      >
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{t("iam.roles.deleteDialog.title")}</AlertDialogTitle>
            <AlertDialogDescription>{t("iam.roles.deleteDialog.description")}</AlertDialogDescription>
          </AlertDialogHeader>
          <div className="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm">
            {deleteRoleTarget}
          </div>
          <AlertDialogFooter>
            <AlertDialogCancel>{t("common.actions.cancel")}</AlertDialogCancel>
            <AlertDialogAction variant="destructive" onClick={deleteRole}>
              {t("common.actions.delete")}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog
        open={deletePolicyTarget !== null}
        onOpenChange={(open) => !open && setDeletePolicyTarget(null)}
      >
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{t("iam.policies.deleteDialog.title")}</AlertDialogTitle>
            <AlertDialogDescription>{t("iam.policies.deleteDialog.description")}</AlertDialogDescription>
          </AlertDialogHeader>
          <div className="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm">
            {deletePolicyTarget}
          </div>
          <AlertDialogFooter>
            <AlertDialogCancel>{t("common.actions.cancel")}</AlertDialogCancel>
            <AlertDialogAction variant="destructive" onClick={deletePolicy}>
              {t("common.actions.delete")}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog
        open={deleteTenantTarget !== null}
        onOpenChange={(open) => !open && setDeleteTenantTarget(null)}
      >
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{t("iam.tenants.deleteDialog.title")}</AlertDialogTitle>
            <AlertDialogDescription>{t("iam.tenants.deleteDialog.description")}</AlertDialogDescription>
          </AlertDialogHeader>
          <div className="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm">
            {deleteTenantTarget}
          </div>
          <AlertDialogFooter>
            <AlertDialogCancel>{t("common.actions.cancel")}</AlertDialogCancel>
            <AlertDialogAction variant="destructive" onClick={deleteTenant}>
              {t("common.actions.delete")}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </>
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
