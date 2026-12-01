<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import type {
  AgentProfileDto,
  AgentProbeDto,
  AgentProbeOperationDto,
  AgentRole,
  OperationDto,
  PermissionPolicy,
  RuntimeSettingsDto,
} from '../api/contracts.generated'
import { api, message, mutation } from '../api/client'
import { useCollection } from '../composables/collection'
import { date, parseObject, poll, selectionEpoch } from '../composables/forms'
import { useFeedback } from '../stores/feedback'
import SettingsTabs from '../components/SettingsTabs.vue'
import StatusBadge from '../components/StatusBadge.vue'
import StringArrayEditor from '../components/StringArrayEditor.vue'
import UiSelect, { type SelectOption } from '../components/UiSelect.vue'

type Draft = AgentProfileDto & { environmentJson: string; sessionJson: string }

const feedback = useFeedback()

function blank(): AgentProfileDto {
  return {
    id: '00000000-0000-0000-0000-000000000000',
    name: '',
    role: 'Worker',
    executable: '',
    arguments: [],
    environment: {},
    capabilityDescription: '',
    capabilityTags: [],
    instructions: '',
    sessionOptions: null,
    maxConcurrency: 1,
    timeouts: {
      startupSeconds: null,
      runMinutes: null,
      cancellationGraceSeconds: null,
    },
    permissionPolicy: 'AllowOnce',
    enabled: true,
    version: 0,
  }
}

const {
  filtered,
  items,
  search,
  draft,
  saved,
  dirty,
  loading,
  busy,
  error,
  notice,
  select,
  create,
  reload,
  save,
  discard,
} = useCollection<AgentProfileDto, Draft>(
  '/agent-profiles',
  blank,
  (a) => ({
    ...a,
    environmentJson: JSON.stringify(a.environment, null, 2),
    sessionJson: a.sessionOptions
      ? JSON.stringify(a.sessionOptions, null, 2)
      : '',
  }),
  (d) => {
    const { environmentJson, sessionJson, ...a } = d
    return {
      ...a,
      environment: parseObject(environmentJson, '环境变量'),
      sessionOptions: sessionJson.trim() ? JSON.parse(sessionJson) : null,
      timeouts: {
        startupSeconds: a.timeouts.startupSeconds || null,
        runMinutes: a.timeouts.runMinutes || null,
        cancellationGraceSeconds: a.timeouts.cancellationGraceSeconds || null,
      },
    }
  },
)

const runtime = ref<RuntimeSettingsDto | null>(null),
  defaultBusy = ref(false),
  defaultError = ref(''),
  defaultNotice = ref(''),
  saveRuntime = mutation()

const dispatcherOptions = computed<SelectOption[]>(() => [
  { value: '', label: '未配置默认分配 Agent' },
  ...items.value
    .filter((a) => a.role === 'Dispatcher' && a.enabled)
    .map((a) => ({
      value: a.id,
      label: a.name,
      meta: a.executable,
      badge: '分配',
      tone: 'info' as const,
    })),
])

const roleOptions: SelectOption[] = [
  { value: 'Worker', label: '实施 Agent', meta: '在独立工作区执行任务' },
  { value: 'Dispatcher', label: '分配 Agent', meta: '分析需求并分配执行者' },
]

const permissionOptions: SelectOption[] = [
  { value: 'AllowOnce', label: '允许本次工具请求', meta: '自动放行单次工作区工具调用' },
  { value: 'Reject', label: '拒绝工具请求', meta: '严格禁止自主工具审批请求' },
]

async function loadRuntime() {
  try {
    runtime.value = await api<RuntimeSettingsDto>('/settings/runtime')
    defaultError.value = ''
  } catch (e) {
    defaultError.value = message(e)
  }
}

onMounted(loadRuntime)

async function setDefault(value: string) {
  if (!runtime.value || defaultBusy.value) return
  const id = value || null
  defaultBusy.value = true
  defaultNotice.value = ''
  defaultError.value = ''
  try {
    runtime.value = await saveRuntime(
      '/settings/runtime',
      { ...runtime.value, dispatcherAgentProfileId: id },
      runtime.value.version,
    )
    defaultNotice.value = '默认分配 Agent 已保存'
    feedback.success('默认分配 Agent 配置已更新。', '调度配置已保存')
  } catch (e) {
    const msg = message(e)
    defaultError.value = msg
    feedback.error(msg, '更新默认 Agent 失败')
  } finally {
    defaultBusy.value = false
  }
}

const probe = ref<AgentProbeDto | null>(null),
  probesById = ref<Record<string, AgentProbeDto | null>>({}),
  operation = ref<OperationDto | null>(null),
  operationVersion = ref<number | null>(null),
  probeError = ref(''),
  probing = ref(false)

function probeSummary(item: AgentProfileDto): {
  tone: 'neutral' | 'warning' | 'success' | 'danger'
  label: string
} {
  const result = probesById.value[item.id]
  if (!result) return { tone: 'neutral', label: '未检测' }
  if (result.configurationVersion !== item.version)
    return { tone: 'warning', label: '探测已过期' }
  return result.succeeded
    ? { tone: 'success', label: '探测正常' }
    : { tone: 'danger', label: '探测异常' }
}

let probeListRequest = 0
async function loadProbeSummaries(list: AgentProfileDto[]) {
  const request = ++probeListRequest
  const entries = await Promise.all(
    list.map(async (item) => {
      try {
        const result = await api<AgentProbeDto | null>(
          `/agent-profiles/${item.id}/probe`,
        )
        return [item.id, result] as const
      } catch {
        return [item.id, probesById.value[item.id] ?? null] as const
      }
    }),
  )
  if (request === probeListRequest)
    probesById.value = Object.fromEntries(entries)
}

watch(
  () => items.value.map((x) => `${x.id}:${x.version}`).join(','),
  () => {
    if (items.value.length) void loadProbeSummaries(items.value)
    else probesById.value = {}
  },
)

const selected = computed(() => `${saved.value?.id}:${saved.value?.version}`),
  epoch = selectionEpoch(selected)

const active = computed(
  () =>
    !!operation.value &&
    ['Pending', 'Leased', 'Running', 'Reconciling'].includes(
      operation.value.status,
    ),
)

const stale = computed(
  () =>
    !!probe.value && probe.value.configurationVersion !== saved.value?.version,
)

const statusLabels: Record<string, string> = {
  Pending: '排队中',
  Leased: '已领取',
  Running: '探测中',
  Reconciling: '等待运行核查',
  Succeeded: '探测完成',
  Failed: '探测失败',
  Cancelled: '已取消',
}

let diagnosticRequest = 0
async function diagnostics() {
  const request = ++diagnosticRequest
  if (!saved.value) return
  const sameSelection = epoch(),
    valid = () => sameSelection() && request === diagnosticRequest,
    id = saved.value.id
  try {
    const [last, latest] = await Promise.all([
      api<AgentProbeDto | null>(`/agent-profiles/${id}/probe`),
      api<AgentProbeOperationDto | null>(
        `/agent-profiles/${id}/probe-operation`,
      ),
    ])
    if (valid()) {
      probe.value = last
      probesById.value = { ...probesById.value, [id]: last }
      operation.value = latest?.operation ?? null
      operationVersion.value = latest?.configurationVersion ?? null
      probeError.value = ''
    }
  } catch (e) {
    if (valid()) probeError.value = message(e)
  }
}

async function startProbe() {
  if (!saved.value || dirty.value || active.value || probing.value) return
  probing.value = true
  probeError.value = ''
  const valid = epoch()
  try {
    const result = await api<{ operationId: string }>(
      `/agent-profiles/${saved.value.id}/probe`,
      'POST',
      {
        operationId: crypto.randomUUID(),
        expectedVersion: saved.value.version,
      },
    )
    const op = await api<OperationDto>(`/operations/${result.operationId}`)
    feedback.info('Runner 正在与 ACP Agent 执行握手探测…', '连接探测已发起')
    if (valid()) {
      operation.value = op
      await diagnostics()
    }
  } catch (e) {
    if (valid()) {
      const msg = message(e)
      probeError.value = msg
      feedback.error(msg, '发起探测失败')
    }
  } finally {
    probing.value = false
  }
}

watch(selected, () => {
  probe.value = null
  operation.value = null
  operationVersion.value = null
  probeError.value = ''
  void diagnostics()
  void loadRuntime()
})

poll(diagnostics, 2500)
</script>

<template>
  <section class="page-hero">
    <div class="page-hero-copy">
      <h1 class="hero-title">系统配置</h1>
    </div>
  </section>

  <SettingsTabs />

  <div v-if="error" class="alert error" role="alert">
    <span>{{ error }}</span>
    <button class="text-button" @click="reload">重新加载配置</button>
  </div>
  <div v-if="notice" class="alert success" role="status">{{ notice }}</div>

  <div class="settings-columns">
    <section v-spotlight class="card spotlight list-panel">
      <div class="section-title">
        <h2>
          Agent 列表 <span class="count mono">{{ items.length }}</span>
        </h2>
        <button class="primary" :disabled="busy" @click="create">
          ＋ 新建 Agent
        </button>
      </div>
      <input
        v-model="search"
        type="search"
        class="search"
        placeholder="搜索 Agent 名称"
        aria-label="搜索 Agent"
      />
      <p v-if="loading" class="empty-state">正在加载 Agent…</p>
      <p v-else-if="!filtered.length" class="empty-state">
        {{
          search
            ? '没有匹配的 Agent'
            : '还没有 Agent，先添加一个已安装的 ACP 工具。'
        }}
      </p>

      <TransitionGroup name="list-kinetic" tag="div">
        <div
          v-for="item in filtered"
          :key="item.id"
          class="list-item"
          :class="{ selected: saved?.id === item.id }"
        >
          <button class="list-select" :disabled="busy" @click="select(item)">
            <span class="item-heading">
              <strong>{{ item.name }}</strong>
              <StatusBadge :tone="item.role === 'Dispatcher' ? 'info' : 'neutral'">
                {{ item.role === 'Dispatcher' ? '分配 Agent' : '实施 Agent' }}
              </StatusBadge>
              <StatusBadge :tone="probeSummary(item).tone">
                {{ probeSummary(item).label }}
              </StatusBadge>
            </span>
            <span v-if="item.capabilityDescription" class="item-description">{{ item.capabilityDescription }}</span>
            <span v-if="item.capabilityTags.length" class="tag-row">
              <span
                v-for="tag in item.capabilityTags"
                :key="tag"
                class="badge neutral"
              >
                {{ tag }}
              </span>
            </span>
            <span class="small muted">
              {{ item.enabled ? '已启用' : '已禁用' }} · 并发 {{ item.maxConcurrency }}
              <span v-if="runtime?.dispatcherAgentProfileId === item.id">
                · 默认分配 Agent
              </span>
            </span>
          </button>
        </div>
      </TransitionGroup>

      <div class="default-agent">
        <h3>默认分配 Agent</h3>
        <UiSelect
          :model-value="runtime?.dispatcherAgentProfileId || ''"
          :options="dispatcherOptions"
          :disabled="!runtime || defaultBusy"
          aria-label="默认分配 Agent"
          @update:model-value="setDefault"
        />
        <p v-if="defaultError" class="error-text">
          {{ defaultError }}
          <button class="text-button" @click="loadRuntime">重新加载</button>
        </p>
        <p v-if="defaultNotice" class="success-text" role="status">
          {{ defaultNotice }}
        </p>
      </div>
    </section>

    <section v-spotlight class="card spotlight editor-panel">
      <template v-if="draft">
        <div class="section-title">
          <h2>{{ saved ? '编辑 Agent' : '新建 Agent' }}</h2>
          <StatusBadge v-if="dirty" tone="warning">未保存</StatusBadge>
          <span v-else class="muted small">版本 {{ saved?.version }}</span>
        </div>

        <form @submit.prevent="save">
          <fieldset :disabled="busy">
            <label>
              Agent 名称 <span class="required">*</span>
              <input
                v-model="draft.name"
                required
                maxlength="200"
                placeholder="例如：Claude Code"
              />
            </label>

            <div class="form-grid">
              <div class="field-group">
                <label>角色</label>
                <UiSelect
                  :model-value="draft.role"
                  :options="roleOptions"
                  aria-label="Agent 角色"
                  @update:model-value="draft.role = $event as AgentRole"
                />
              </div>
              <label style="margin-top: 16px">
                最大并发
                <input
                  v-model.number="draft.maxConcurrency"
                  type="number"
                  min="1"
                  required
                />
              </label>
            </div>

            <label class="checkbox">
              <input v-model="draft.enabled" type="checkbox" />
              <span>启用此 Agent</span>
            </label>

            <label>
              能力描述
              <textarea
                v-model="draft.capabilityDescription"
                rows="2"
                placeholder="适合处理的任务类型"
              />
            </label>

            <label>能力标签</label>
            <StringArrayEditor v-model="draft.capabilityTags" label="标签" />

            <h3>ACP 启动配置</h3>
            <label>
              启动程序 <span class="required">*</span>
              <input
                v-model="draft.executable"
                required
                placeholder="例如 node 或可执行文件路径"
                class="mono"
              />
            </label>

            <label>启动参数数组</label>
            <StringArrayEditor v-model="draft.arguments" label="参数" />

            <div class="diagnostic">
              <div class="section-title">
                <strong>连接探测</strong>
                <button
                  type="button"
                  class="secondary"
                  :disabled="!saved || dirty || probing || active"
                  @click="startProbe"
                >
                  {{ probing || active ? '探测处理中…' : '探测已保存配置' }}
                </button>
              </div>
              <p v-if="operation" class="diagnostic-row">
                <StatusBadge
                  :tone="operation.status === 'Failed' ? 'danger' : 'info'"
                >
                  {{ statusLabels[operation.status] }}
                </StatusBadge>
                <span class="small muted">
                  配置 v{{ operationVersion }}{{ operationVersion !== saved?.version ? '（旧版本）' : '' }}
                </span>
              </p>
              <p v-if="probeError" class="error-text">{{ probeError }}</p>
              <p v-if="operation?.error" class="error-text">
                {{ operation.error.detail }}
              </p>
              <template v-if="probe">
                <p class="diagnostic-row">
                  <StatusBadge
                    :tone="
                      stale ? 'warning' : probe.succeeded ? 'success' : 'danger'
                    "
                  >
                    {{
                      stale
                        ? '结果已过期'
                        : probe.succeeded
                          ? '该次探测成功'
                          : '该次探测失败'
                    }}
                  </StatusBadge>
                  <span class="small muted">
                    配置 v{{ probe.configurationVersion }} · {{ date(probe.probedAtUtc) }}
                  </span>
                </p>
                <p v-if="probe.error" class="error-text">
                  {{ probe.error.detail }}
                </p>
                <template v-if="probe.capabilities">
                  <p class="small mono">
                    {{ probe.capabilities.name || 'Agent 未报告名称' }}
                    {{ probe.capabilities.version }} · ACP
                    {{ probe.capabilities.protocolVersion }} ·
                    {{
                      probe.capabilities.loadSession
                        ? '支持会话恢复'
                        : '未声明会话恢复'
                    }}
                  </p>
                  <details>
                    <summary>查看实际能力</summary>
                    <pre>{{
                      JSON.stringify(
                        probe.capabilities.agentCapabilities,
                        null,
                        2,
                      )
                    }}</pre>
                  </details>
                </template>
              </template>
            </div>

            <label>
              Agent 指令
              <textarea
                v-model="draft.instructions"
                rows="4"
                placeholder="该 Agent 执行任务时应遵守的要求"
              />
            </label>

            <details>
              <summary>高级设置 · 环境、会话与时限</summary>
              <label>
                环境变量（JSON 对象）
                <textarea
                  v-model="draft.environmentJson"
                  rows="4"
                  class="mono"
                  spellcheck="false"
                />
              </label>
              <label>
                会话选项（JSON，可留空）
                <textarea
                  v-model="draft.sessionJson"
                  rows="3"
                  class="mono"
                  spellcheck="false"
                />
              </label>
              <div class="field-group">
                <label>工具请求策略</label>
                <UiSelect
                  :model-value="draft.permissionPolicy"
                  :options="permissionOptions"
                  aria-label="工具请求策略"
                  @update:model-value="draft.permissionPolicy = $event as PermissionPolicy"
                />
              </div>
              <div class="form-grid">
                <label>
                  启动超时（秒）
                  <input
                    v-model.number="draft.timeouts.startupSeconds"
                    type="number"
                    min="1"
                    placeholder="继承"
                  />
                </label>
                <label>
                  运行超时（分钟）
                  <input
                    v-model.number="draft.timeouts.runMinutes"
                    type="number"
                    min="1"
                    placeholder="继承"
                  />
                </label>
                <label>
                  取消等待（秒）
                  <input
                    v-model.number="draft.timeouts.cancellationGraceSeconds"
                    type="number"
                    min="1"
                    placeholder="继承"
                  />
                </label>
              </div>
            </details>

            <div class="save-bar">
              <span class="muted small">
                {{ dirty ? '修改尚未保存' : '当前配置已保存' }}
              </span>
              <button type="button" class="secondary" @click="discard">
                放弃修改
              </button>
              <button class="primary" type="submit" :disabled="!dirty">
                {{ busy ? '保存中…' : '保存 Agent' }}
              </button>
            </div>
          </fieldset>
        </form>
      </template>
      <div v-else class="empty-state editor-empty">
        <div class="empty-symbol">◈</div>
        <span>从左侧选择一个 Agent 查看配置，或点击“新建 Agent”。</span>
      </div>
    </section>
  </div>
</template>
