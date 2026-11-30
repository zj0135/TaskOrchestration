<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import type {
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
const canAddInput = computed(
  () =>
    detail.value?.task.allowedActions.includes('AddInput') ||
    detail.value?.task.allowedActions.includes('Continue'),
)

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
        <RouterLink
          v-if="detail.currentArtifactId"
          :to="`/tasks/${detail.task.id}/artifacts/${detail.currentArtifactId}`"
          class="primary button-link"
        >
          查看成果
        </RouterLink>
      </div>
    </div>

    <div v-if="actionError" class="alert error" role="alert">
      {{ actionError }}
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
              :kind="
                detail.task.status === 'Completed' ? 'Continue' : 'Supplement'
              "
              :placeholder="
                detail.task.status === 'Completed'
                  ? '输入继续修改的要求…'
                  : '补充说明或调整任务要求…'
              "
              @submitted="onInputSubmitted"
            />
          </div>
        </template>

        <template v-else-if="activeTab === 'changes'">
          <div v-if="changes && changes.changes.length" class="table-wrap">
            <p class="small muted">
              共 {{ changes.changes.length }} 个变更文件（+{{
                changes.addedLines
              }}
              -{{ changes.deletedLines }}）
            </p>
          </div>
          <div v-else class="empty-state">
            <p>{{ changes?.summary || '暂无可展示的代码变更。' }}</p>
          </div>
        </template>

        <template v-else-if="activeTab === 'validation'">
          <div class="empty-state" v-if="validation && !validation.configured">
            <StatusBadge tone="neutral">未配置自动验证</StatusBadge>
            <p class="muted" style="margin-top: 10px">
              {{ validation.message }}
            </p>
          </div>
          <div
            class="empty-state"
            v-else-if="validation && !validation.commands.length"
          >
            <StatusBadge tone="info">{{ validation.status }}</StatusBadge>
            <p class="muted" style="margin-top: 10px">
              {{ validation.message }}
            </p>
          </div>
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
              <span class="criteria-mark">○</span>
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

        <section class="card">
          <h2>当前变更摘要</h2>
          <p class="small muted">
            {{ changes?.summary || '暂无可展示的代码变更。' }}
          </p>
        </section>
      </aside>
    </div>
  </template>
</template>
