<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import type {
  ChangeKind,
  DeliveryStatus,
  RunDto,
  TaskChangesDto,
  TaskDetailDto,
  TaskEventDto,
  TaskInputDto,
  TaskValidationDto,
} from '../api/contracts.generated'
import { api, message } from '../api/client'
import { subscribeTask } from '../api/signalr'
import { date } from '../composables/forms'
import {
  formatBytes,
  formatDuration,
  inputDeliveryLabels,
  inputKindLabels,
  runStatusMeta,
  taskStatusMeta,
  type BadgeTone,
} from '../composables/tasks'
import EventTimeline from '../components/EventTimeline.vue'
import RepositoryBadge from '../components/RepositoryBadge.vue'
import StatusBadge from '../components/StatusBadge.vue'
import TaskInputComposer from '../components/TaskInputComposer.vue'

type TabKey = 'progress' | 'changes' | 'validation' | 'runs'

const route = useRoute()
const router = useRouter()

const taskId = computed(() => String(route.params.id || ''))
const activeTab = computed<TabKey>(() => {
  const t = route.query.tab
  return t === 'changes' || t === 'validation' || t === 'runs' ? t : 'progress'
})

const detail = ref<TaskDetailDto | null>(null)
const events = ref<TaskEventDto[]>([])
const runs = ref<RunDto[]>([])
const changes = ref<TaskChangesDto | null>(null)
const validation = ref<TaskValidationDto | null>(null)
const selectedRunFilter = ref<string>('')

const loading = ref(true)
const error = ref('')
const actionBusy = ref(false)
const actionError = ref('')
const liveConnected = ref(false)
const showContinueModal = ref(false)
const continueText = ref('')

const changeKindMeta: Record<ChangeKind, { label: string; tone: BadgeTone }> = {
  Added: { label: '新增', tone: 'success' },
  Modified: { label: '修改', tone: 'info' },
  Deleted: { label: '删除', tone: 'danger' },
  Renamed: { label: '重命名', tone: 'warning' },
  Copied: { label: '复制', tone: 'info' },
  PropertyChanged: { label: '属性', tone: 'neutral' },
}

let eventCursor: string | null = null
let unsubscribe: (() => void) | null = null
let cancelOpId = ''
let cancelVersion = -1
let retryOpId = ''
let retryVersion = -1

const visibleEvents = computed(() =>
  selectedRunFilter.value
    ? events.value.filter((e) => e.runId === selectedRunFilter.value)
    : events.value,
)

const criteriaLines = computed(() =>
  (detail.value?.task.acceptanceCriteria || '')
    .split('\n')
    .map((x) => x.trim())
    .filter(Boolean),
)

const canCancel = computed(() =>
  detail.value?.task.allowedActions.includes('Cancel'),
)
const canRetry = computed(() =>
  detail.value?.task.allowedActions.includes('Retry'),
)
const canContinue = computed(() =>
  Boolean(
    detail.value?.task.allowedActions.includes('Continue') &&
      detail.value?.currentArtifactId,
  ),
)
const canAddInput = computed(() =>
  detail.value?.task.allowedActions.includes('AddInput'),
)
const validationPassedFresh = computed(() =>
  Boolean(
    detail.value &&
      validation.value &&
      validation.value.configured &&
      validation.value.passed &&
      validation.value.status === 'Passed' &&
      validation.value.requirementVersion === detail.value.task.requirementVersion,
  ),
)
const validationBadge = computed<{ label: string; tone: BadgeTone }>(() => {
  if (!validation.value) return { label: '未知', tone: 'neutral' }
  if (validation.value.status === 'Stale') return { label: '已过期', tone: 'warning' }
  if (!validation.value.configured) return { label: '未配置', tone: 'warning' }
  return validation.value.passed
    ? { label: '通过', tone: 'success' }
    : { label: '未通过', tone: 'danger' }
})

function deliveryStatusText(status: DeliveryStatus) {
  switch (status) {
    case 'Pending':
      return '待交付'
    case 'InProgress':
      return '交付中'
    case 'Uncertain':
      return '待核实'
    case 'Succeeded':
      return '已交付'
    case 'Failed':
      return '交付失败'
    default:
      return '未交付'
  }
}

function deliveryStatusTone(status: DeliveryStatus): BadgeTone {
  switch (status) {
    case 'Succeeded':
      return 'success'
    case 'Uncertain':
      return 'warning'
    case 'Failed':
      return 'danger'
    case 'Pending':
    case 'InProgress':
      return 'info'
    default:
      return 'neutral'
  }
}

function mergeEvents(incoming: TaskEventDto[]) {
  if (!incoming.length) return
  const map = new Map<string, TaskEventDto>()
  for (const e of events.value) map.set(e.eventId, e)
  for (const e of incoming) map.set(e.eventId, e)
  const sorted = Array.from(map.values()).sort(
    (a, b) => Number(a.eventId) - Number(b.eventId),
  )
  events.value = sorted
  if (sorted.length > 0) eventCursor = sorted[sorted.length - 1].eventId
}

async function catchUpEvents() {
  if (!taskId.value) return
  try {
    let after = eventCursor
    let more = true
    while (more) {
      const qs = after ? `?after=${encodeURIComponent(after)}` : ''
      const page = await api<{
        items: TaskEventDto[]
        nextCursor: string | null
        hasMore: boolean
      }>(`/tasks/${taskId.value}/events${qs}`)
      mergeEvents(page.items)
      after = page.nextCursor
      more = page.hasMore
      if (!page.items.length) break
    }
  } catch {
    // Next reconnect or refresh will catch up.
  }
}

async function loadSnapshot() {
  if (!taskId.value) return
  try {
    const [d, r, c, v] = await Promise.all([
      api<TaskDetailDto>(`/tasks/${taskId.value}`),
      api<RunDto[]>(`/tasks/${taskId.value}/runs`),
      api<TaskChangesDto>(`/tasks/${taskId.value}/changes`),
      api<TaskValidationDto>(`/tasks/${taskId.value}/validation`),
    ])
    detail.value = d
    runs.value = r
    changes.value = c
    validation.value = v
    error.value = ''
  } catch (e) {
    error.value = message(e)
  } finally {
    loading.value = false
  }
}

async function initializeTask() {
  loading.value = true
  events.value = []
  eventCursor = null
  selectedRunFilter.value = ''
  unsubscribe?.()
  unsubscribe = null

  await loadSnapshot()
  await catchUpEvents()

  if (detail.value) {
    unsubscribe = await subscribeTask(taskId.value, {
      onTaskUpdated: () => void loadSnapshot(),
      onEventsAdded: (incoming) => {
        mergeEvents(incoming)
        void loadSnapshot()
      },
      onReconnected: () => {
        void loadSnapshot()
        void catchUpEvents()
      },
      onStateChange: (connected) => {
        liveConnected.value = connected
      },
    })
  }
}

function setTab(tab: TabKey) {
  void router.replace({ query: { ...route.query, tab } })
}

function inspectRun(runId: string) {
  selectedRunFilter.value = runId
  setTab('progress')
}

async function stopTask() {
  if (!detail.value || actionBusy.value || !canCancel.value) return
  if (cancelVersion !== detail.value.task.version || !cancelOpId) {
    cancelVersion = detail.value.task.version
    cancelOpId = crypto.randomUUID()
  }
  actionBusy.value = true
  actionError.value = ''
  try {
    await api(`/tasks/${taskId.value}/cancel`, 'POST', {
      operationId: cancelOpId,
      expectedVersion: cancelVersion,
    })
    cancelOpId = ''
    await loadSnapshot()
    await catchUpEvents()
  } catch (e) {
    actionError.value = message(e)
  } finally {
    actionBusy.value = false
  }
}

async function retryTask() {
  if (!detail.value || actionBusy.value || !canRetry.value) return
  if (retryVersion !== detail.value.task.version || !retryOpId) {
    retryVersion = detail.value.task.version
    retryOpId = crypto.randomUUID()
  }
  actionBusy.value = true
  actionError.value = ''
  try {
    await api(`/tasks/${taskId.value}/retry`, 'POST', {
      operationId: retryOpId,
      expectedVersion: retryVersion,
    })
    retryOpId = ''
    await loadSnapshot()
    await catchUpEvents()
  } catch (e) {
    actionError.value = message(e)
  } finally {
    actionBusy.value = false
  }
}

function onInputSubmitted(_: TaskInputDto) {
  void loadSnapshot()
  void catchUpEvents()
}

async function verifyDelivery() {
  if (!detail.value || actionBusy.value) return
  actionBusy.value = true
  actionError.value = ''
  try {
    await api(`/tasks/${taskId.value}/deliver/verify`, 'POST', {
      operationId: crypto.randomUUID(),
      expectedVersion: detail.value.task.version,
    })
    await loadSnapshot()
    await catchUpEvents()
  } catch (e) {
    actionError.value = message(e)
  } finally {
    actionBusy.value = false
  }
}

async function submitContinue() {
  if (!detail.value || !detail.value.currentArtifactId || !continueText.value.trim()) return
  actionBusy.value = true
  actionError.value = ''
  try {
    await api(`/tasks/${taskId.value}/continue`, 'POST', {
      operationId: crypto.randomUUID(),
      expectedVersion: detail.value.task.version,
      requirementVersion: detail.value.task.requirementVersion,
      artifactId: detail.value.currentArtifactId,
      instructions: continueText.value.trim(),
    })
    showContinueModal.value = false
    continueText.value = ''
    await loadSnapshot()
    await catchUpEvents()
  } catch (e) {
    actionError.value = message(e)
  } finally {
    actionBusy.value = false
  }
}

watch(taskId, () => void initializeTask())
onMounted(() => void initializeTask())
onUnmounted(() => unsubscribe?.())
</script>

<template>
  <p v-if="loading && !detail" class="empty-state">正在加载任务详情…</p>

  <section v-else-if="error && !detail" class="card placeholder">
    <h2>无法读取任务</h2>
    <p class="error-text">{{ error }}</p>
    <RouterLink to="/tasks" class="primary button-link">返回看板</RouterLink>
  </section>

  <template v-else-if="detail">
    <div class="page-heading">
      <div>
        <div class="detail-breadcrumb small muted">
          <RouterLink to="/tasks">任务看板</RouterLink>
          <span>/</span>
          <span class="mono">{{ detail.task.displayNumber }}</span>
          <StatusBadge :tone="liveConnected ? 'success' : 'neutral'">
            {{ liveConnected ? '实时' : '离线重连中' }}
          </StatusBadge>
        </div>
        <div class="detail-title-row">
          <h1>{{ detail.task.title }}</h1>
          <StatusBadge
            v-if="detail.task.cancellationRequested"
            tone="warning"
          >
            正在取消
          </StatusBadge>
          <StatusBadge v-else :tone="taskStatusMeta[detail.task.status].tone">
            {{ taskStatusMeta[detail.task.status].label }}
          </StatusBadge>
        </div>
        <p class="small muted">
          {{ detail.projectName }} ·
          <RepositoryBadge :type="detail.repositoryType" /> ·
          <span class="mono">{{ detail.task.sourceBranch.displayName }}</span>
          · 需求 v{{ detail.task.requirementVersion }}
        </p>
      </div>
      <div class="heading-actions">
        <button
          v-if="canCancel"
          type="button"
          class="secondary danger-text"
          :disabled="actionBusy"
          @click="stopTask"
        >
          ■ 停止执行
        </button>
        <button
          v-if="canRetry"
          type="button"
          class="primary"
          :disabled="actionBusy"
          @click="retryTask"
        >
          ↻ 重试运行
        </button>
        <button
          v-if="detail.task.deliveryStatus === 'Uncertain'"
          type="button"
          class="primary"
          :disabled="actionBusy"
          @click="verifyDelivery"
        >
          核实远端交付
        </button>
        <button
          v-if="canContinue"
          type="button"
          class="secondary"
          :disabled="actionBusy"
          @click="showContinueModal = true"
        >
          继续修改
        </button>
        <RouterLink
          v-if="detail.currentArtifactId"
          :to="`/tasks/${detail.task.id}/artifacts/${detail.currentArtifactId}`"
          class="primary button-link"
        >
          查看成果与交付
        </RouterLink>
      </div>
    </div>

    <div v-if="actionError" class="alert error" role="alert">
      {{ actionError }}
    </div>

    <div v-if="detail.task.deliveryStatus === 'Uncertain'" class="alert warning-banner">
      <strong>远端交付状态待核实：</strong>
      {{ detail.delivery?.errorMessage || '交付结果待确认，请核实远端提交状态，系统不会自动重推覆盖。' }}
    </div>

    <div
      v-else-if="detail.task.status === 'Ready' && detail.task.deliveryStatus === 'Failed'"
      class="alert error"
    >
      <strong>上次交付未完成：</strong>
      {{ detail.delivery?.errorMessage || detail.task.waitingReason || '请查看时间线或成果页核对冲突原因。' }}
    </div>

    <div v-if="detail.task.cancellationRequested" class="alert warning-banner">
      已发送停止请求，正在等待 Runner 核实相关进程完全退出…
    </div>

    <div
      v-else-if="
        detail.task.status === 'Submitted' && detail.task.waitingReason
      "
      class="alert warning-banner"
    >
      <strong>等待调度配置：</strong>{{ detail.task.waitingReason }}
      <RouterLink to="/settings/agents" class="text-button"
        >前往配置默认分配 Agent →</RouterLink
      >
    </div>

    <div
      v-else-if="detail.task.status === 'WaitingInput'"
      class="card waiting-card"
    >
      <h3>需要您的输入</h3>
      <p>{{ detail.task.waitingReason || 'Agent 等待进一步说明。' }}</p>
      <TaskInputComposer
        :task-id="detail.task.id"
        :version="detail.task.version"
        kind="Answer"
        placeholder="输入您的回答或补充说明…"
        button-label="提交回答并继续"
        @submitted="onInputSubmitted"
      />
    </div>

    <div v-else-if="detail.task.status === 'Failed'" class="alert error">
      <strong>执行失败：</strong>{{ detail.task.waitingReason || '请查看时间线或运行历史排查原因。' }}
    </div>

    <div class="detail-columns">
      <section class="card detail-main">
        <nav class="settings-tabs" aria-label="任务详情页签">
          <button
            type="button"
            class="tab-button"
            :class="{ active: activeTab === 'progress' }"
            @click="setTab('progress')"
          >
            执行进展
          </button>
          <button
            type="button"
            class="tab-button"
            :class="{ active: activeTab === 'changes' }"
            @click="setTab('changes')"
          >
            代码变更
          </button>
          <button
            type="button"
            class="tab-button"
            :class="{ active: activeTab === 'validation' }"
            @click="setTab('validation')"
          >
            验证结果
          </button>
          <button
            type="button"
            class="tab-button"
            :class="{ active: activeTab === 'runs' }"
            @click="setTab('runs')"
          >
            运行历史 <span class="count">{{ runs.length }}</span>
          </button>
        </nav>

        <template v-if="activeTab === 'progress'">
          <div v-if="selectedRunFilter" class="alert info-box run-filter-bar">
            <span>当前仅查看特定历史运行的事件记录（不会覆盖任务当前状态）。</span>
            <button
              type="button"
              class="text-button"
              @click="selectedRunFilter = ''"
            >
              返回完整时间线
            </button>
          </div>
          <EventTimeline :events="visibleEvents" />
          <div v-if="canAddInput" class="detail-composer">
            <TaskInputComposer
              :task-id="detail.task.id"
              :version="detail.task.version"
              kind="Supplement"
              placeholder="补充说明或调整任务要求…"
              @submitted="onInputSubmitted"
            />
          </div>
          <div v-else-if="canContinue" class="detail-composer">
            <div class="alert info-box run-filter-bar">
              <span>当前已有交付候选或已完成交付，可基于当前成果继续迭代修改需求。</span>
              <button type="button" class="primary" @click="showContinueModal = true">
                继续修改需求
              </button>
            </div>
          </div>
        </template>

        <template v-else-if="activeTab === 'changes'">
          <div v-if="changes && changes.changes.length" class="changes-panel">
            <div class="changes-header">
              <p class="small muted">
                共 {{ changes.changes.length }} 个变更文件（<span class="diff-add">+{{ changes.addedLines }}</span> <span class="diff-del">-{{ changes.deletedLines }}</span>）
                <span v-if="changes.baseRevision"> · 基准 <code class="mono">{{ changes.baseRevision }}</code></span>
              </p>
              <RouterLink
                v-if="changes.artifactId"
                :to="`/tasks/${detail.task.id}/artifacts/${changes.artifactId}`"
                class="text-button"
              >
                打开完整 Diff 与下载页 →
              </RouterLink>
            </div>
            <div class="table-wrap">
              <table class="simple-table">
                <thead>
                  <tr>
                    <th>类型</th>
                    <th>文件路径</th>
                    <th>变更行数</th>
                    <th>说明</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="file in changes.changes" :key="file.id">
                    <td>
                      <StatusBadge :tone="changeKindMeta[file.kind].tone">
                        {{ changeKindMeta[file.kind].label }}
                      </StatusBadge>
                    </td>
                    <td class="mono">
                      <RouterLink
                        v-if="changes.artifactId"
                        :to="`/tasks/${detail.task.id}/artifacts/${changes.artifactId}?fileId=${file.id}`"
                      >
                        {{ file.path }}
                      </RouterLink>
                      <span v-else>{{ file.path }}</span>
                      <div v-if="file.previousPath" class="small muted">
                        原路径：{{ file.previousPath }}
                      </div>
                    </td>
                    <td class="mono">
                      <span class="diff-add">+{{ file.addedLines }}</span>
                      /
                      <span class="diff-del">-{{ file.deletedLines }}</span>
                    </td>
                    <td>
                      <span v-if="file.isBinary" class="tag">二进制</span>
                      <span v-if="file.hasPropertyChanges" class="tag">SVN 属性</span>
                      <span v-if="file.truncated" class="tag">预览截断</span>
                      <span v-if="!file.isBinary && !file.hasPropertyChanges && !file.truncated" class="small muted">
                        {{ formatBytes(file.afterSizeBytes) }}
                      </span>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
          </div>
          <div v-else class="empty-state">
            <p>{{ changes?.summary || '暂无可展示的代码变更。' }}</p>
          </div>
        </template>

        <template v-else-if="activeTab === 'validation'">
          <div v-if="validation" class="validation-panel">
            <div class="section-title">
              <div>
                <StatusBadge :tone="validationBadge.tone">{{ validationBadge.label }}</StatusBadge>
                <span class="small muted" style="margin-left: 10px">
                  对应需求 v{{ validation.requirementVersion }}
                </span>
              </div>
              <span class="small muted" v-if="validation.status === 'Stale'">
                需求已升级，请等待新一轮验证
              </span>
            </div>

            <div v-if="!validation.configured" class="alert warning-banner">
              <strong>未配置自动验证命令：</strong>
              {{ validation.message || '项目未配置自动验证门禁，交付前必须人工核对变更。' }}
            </div>

            <p v-else-if="validation.message" class="small muted" style="margin-bottom: 12px">
              {{ validation.message }}
            </p>

            <ul v-if="validation.unverifiedReasons.length" class="unverified-list">
              <li v-for="(reason, idx) in validation.unverifiedReasons" :key="idx">
                {{ reason }}
              </li>
            </ul>

            <div v-if="validation.commands.length" class="validation-cmd-list">
              <article v-for="(cmd, idx) in validation.commands" :key="idx" class="validation-cmd-card">
                <div class="validation-cmd-head">
                  <StatusBadge :tone="cmd.exitCode === 0 ? 'success' : 'danger'">
                    退出码 {{ cmd.exitCode }}
                  </StatusBadge>
                  <span class="small muted">{{ formatDuration(cmd.durationMilliseconds) }}</span>
                </div>
                <div class="mono validation-cmd-line">
                  {{ cmd.executable }} {{ cmd.arguments.join(' ') }}
                </div>
                <pre v-if="cmd.output" class="validation-cmd-output">{{ cmd.output }}</pre>
                <p v-if="cmd.truncated" class="small muted">输出内容过长已截断</p>
              </article>
            </div>
          </div>
          <div v-else class="empty-state">正在等待验证状态…</div>
        </template>

        <template v-else>
          <p v-if="!runs.length" class="empty-state">尚未产生运行尝试记录。</p>
          <div v-else class="run-list">
            <article v-for="run in runs" :key="run.id" class="run-card">
              <div class="section-title">
                <div>
                  <strong>第 {{ run.attempt }} 次尝试</strong>
                  <span class="badge neutral" style="margin-left: 8px">{{
                    run.role === 'Dispatcher' ? '分配 Agent' : '实施 Agent'
                  }}</span>
                  <span class="badge neutral" style="margin-left: 6px"
                    >需求 v{{ run.requirementVersion }}</span
                  >
                </div>
                <StatusBadge :tone="runStatusMeta[run.status].tone">
                  {{ runStatusMeta[run.status].label }}
                </StatusBadge>
              </div>
              <dl class="summary-list small">
                <div>
                  <dt>Runner</dt>
                  <dd class="mono">{{ run.runnerId }}</dd>
                </div>
                <div>
                  <dt>开始 / 结束</dt>
                  <dd>
                    {{ date(run.startedAtUtc) }} / {{ date(run.finishedAtUtc) }}
                  </dd>
                </div>
                <div>
                  <dt>活跃耗时</dt>
                  <dd>{{ formatDuration(run.activeElapsedMilliseconds) }}</dd>
                </div>
                <div v-if="run.baseRevision">
                  <dt>基准版本</dt>
                  <dd class="mono">{{ run.baseRevision }}</dd>
                </div>
                <div v-if="run.sessionId">
                  <dt>会话 ID</dt>
                  <dd class="mono">{{ run.sessionId }}</dd>
                </div>
                <div v-if="run.workspacePath">
                  <dt>工作区路径</dt>
                  <dd class="mono">{{ run.workspacePath }}</dd>
                </div>
              </dl>
              <p v-if="run.error" class="error-text" style="margin-top: 8px">
                {{ run.error.detail }}
              </p>
              <button
                type="button"
                class="text-button"
                style="margin-top: 8px"
                @click="inspectRun(run.id)"
              >
                筛选查看该次运行事件 →
              </button>
            </article>
          </div>
        </template>
      </section>

      <aside class="detail-sidebar">
        <section class="card">
          <h2>需求与验收条件</h2>
          <p class="detail-description">{{ detail.task.description }}</p>
          <h3>验收条件</h3>
          <ul class="criteria-list">
            <li v-for="(line, idx) in criteriaLines" :key="idx">
              <span class="criteria-mark" :class="{ passed: validationPassedFresh }">
                {{ validationPassedFresh ? '✓' : '○' }}
              </span>
              <span>{{ line }}</span>
            </li>
          </ul>
          <template v-if="detail.attachments.length">
            <h3>任务附件</h3>
            <ul class="attachment-list">
              <li v-for="att in detail.attachments" :key="att.id">
                <a
                  :href="`/api/attachments/${att.id}/content`"
                  target="_blank"
                  rel="noopener"
                  >{{ att.name }}</a
                >
                <span class="small muted">{{
                  formatBytes(att.lengthBytes)
                }}</span>
              </li>
            </ul>
          </template>
        </section>

        <section class="card">
          <h2>执行信息</h2>
          <dl class="summary-list">
            <div>
              <dt>当前阶段</dt>
              <dd>{{ detail.displayStage }}</dd>
            </div>
            <div>
              <dt>执行 Agent</dt>
              <dd>{{ detail.selectedAgentName || '待分配' }}</dd>
            </div>
            <div>
              <dt>更新时间</dt>
              <dd>{{ date(detail.task.updatedAtUtc) }}</dd>
            </div>
          </dl>
          <template v-if="detail.inputs.length">
            <h3>输入记录</h3>
            <ul class="input-history">
              <li v-for="inp in detail.inputs" :key="inp.id">
                <div class="small">
                  <strong>{{ inputKindLabels[inp.kind] }}</strong> ·
                  <span class="muted">{{
                    inputDeliveryLabels[inp.deliveryStatus]
                  }}</span>
                </div>
                <p class="small">{{ inp.content }}</p>
              </li>
            </ul>
          </template>
        </section>

        <section class="card" v-if="detail.delivery">
          <div class="section-title">
            <h2>交付状态</h2>
            <StatusBadge :tone="deliveryStatusTone(detail.delivery.status)">
              {{ deliveryStatusText(detail.delivery.status) }}
            </StatusBadge>
          </div>
          <dl class="summary-list">
            <div>
              <dt>交付目标</dt>
              <dd class="mono">{{ detail.delivery.target }}</dd>
            </div>
            <div v-if="detail.delivery.branch">
              <dt>远端分支</dt>
              <dd class="mono">{{ detail.delivery.branch }}</dd>
            </div>
            <div v-if="detail.delivery.revision">
              <dt>提交版本</dt>
              <dd class="mono">{{ detail.delivery.revision }}</dd>
            </div>
            <div v-if="detail.delivery.deliveredAtUtc">
              <dt>交付时间</dt>
              <dd>{{ date(detail.delivery.deliveredAtUtc) }}</dd>
            </div>
          </dl>
        </section>

        <section class="card">
          <div class="section-title">
            <h2>当前变更摘要</h2>
            <RouterLink
              v-if="detail.currentArtifactId"
              :to="`/tasks/${detail.task.id}/artifacts/${detail.currentArtifactId}`"
              class="text-button"
            >
              打开成果页 →
            </RouterLink>
          </div>
          <template v-if="changes && changes.changes.length">
            <p class="small">
              {{ changes.changes.length }} 个文件（<span class="diff-add">+{{ changes.addedLines }}</span> <span class="diff-del">-{{ changes.deletedLines }}</span>）
            </p>
            <ul class="attachment-list">
              <li v-for="file in changes.changes.slice(0, 5)" :key="file.id">
                <span class="mono" style="flex: 1; overflow-wrap: anywhere">{{ file.path }}</span>
                <span class="small mono">
                  <span class="diff-add">+{{ file.addedLines }}</span>
                  <span class="diff-del">-{{ file.deletedLines }}</span>
                </span>
              </li>
            </ul>
            <p v-if="changes.changes.length > 5" class="small muted" style="margin-top: 8px">
              其余 {{ changes.changes.length - 5 }} 个文件请在成果页查看。
            </p>
          </template>
          <p v-else class="small muted">
            {{ changes?.summary || '暂无可展示的代码变更。' }}
          </p>
        </section>
      </aside>
    </div>

    <div v-if="showContinueModal" class="modal-backdrop" @click.self="showContinueModal = false">
      <div class="modal-card card">
        <div class="section-title">
          <h3>继续修改需求</h3>
          <button type="button" class="secondary" @click="showContinueModal = false">关闭</button>
        </div>
        <p class="small muted">
          提交后需求版本将升至 v{{ detail.task.requirementVersion + 1 }}，当前旧版成果将失效。
        </p>
        <label>
          修改说明
          <textarea
            v-model="continueText"
            rows="4"
            maxlength="4000"
            placeholder="输入需要继续完善的要求…"
          />
        </label>
        <div class="composer-meta">
          <span class="small muted">{{ continueText.trim().length }} / 4000</span>
          <div class="heading-actions">
            <button type="button" class="secondary" @click="showContinueModal = false">取消</button>
            <button
              type="button"
              class="primary"
              :disabled="actionBusy || !continueText.trim()"
              @click="submitContinue"
            >
              确认继续修改
            </button>
          </div>
        </div>
      </div>
    </div>
  </template>
</template>
