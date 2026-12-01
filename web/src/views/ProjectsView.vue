<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import type {
  AgentProfileDto,
  BranchListDto,
  CommandSpec,
  OperationDto,
  ProjectDto,
} from '../api/contracts.generated'
import { api, message } from '../api/client'
import { useCollection } from '../composables/collection'
import { date, parseObject, poll, selectionEpoch } from '../composables/forms'
import { useFeedback } from '../stores/feedback'
import SettingsTabs from '../components/SettingsTabs.vue'
import RepositoryBadge from '../components/RepositoryBadge.vue'
import StatusBadge from '../components/StatusBadge.vue'
import UiSelect, { type SelectOption } from '../components/UiSelect.vue'
import CommandEditor, {
  type CommandDraft,
} from '../components/CommandEditor.vue'

type Draft = Omit<ProjectDto, 'setupCommands' | 'validationCommands'> & {
  setupCommands: CommandDraft[]
  validationCommands: CommandDraft[]
}

const feedback = useFeedback()
const zero = '00000000-0000-0000-0000-000000000000'

function blank(): ProjectDto {
  return {
    id: zero,
    name: '',
    description: '',
    repositoryType: 'Git',
    repositoryUrl: '',
    defaultBranch: 'main',
    svnBranchLayout: {
      trunkPath: 'trunk',
      branchesPath: 'branches',
      explicitBranches: [],
    },
    setupCommands: [],
    validationCommands: [],
    instructions: '',
    candidateAgentProfileIds: [],
    deliverySettings: {
      mode: 'Manual',
      target: null,
      commitMessageTemplate: '[{taskNumber}] {title}',
    },
    version: 0,
  }
}

const commandDraft = (c: CommandSpec): CommandDraft => ({
  ...c,
  environmentJson: JSON.stringify(c.environment, null, 2),
})

const commandValue = (c: CommandDraft): CommandSpec => ({
  executable: c.executable,
  arguments: c.arguments,
  workingDirectory: c.workingDirectory || null,
  environment: parseObject(c.environmentJson, '命令环境变量'),
  timeoutSeconds: c.timeoutSeconds,
})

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
} = useCollection<ProjectDto, Draft>(
  '/projects',
  blank,
  (p) => ({
    ...p,
    svnBranchLayout: p.svnBranchLayout ?? blank().svnBranchLayout,
    setupCommands: p.setupCommands.map(commandDraft),
    validationCommands: p.validationCommands.map(commandDraft),
  }),
  (p) => ({
    ...p,
    svnBranchLayout:
      p.repositoryType === 'Git'
        ? null
        : {
            trunkPath: p.svnBranchLayout!.trunkPath?.trim() || null,
            branchesPath: p.svnBranchLayout!.branchesPath?.trim() || null,
            explicitBranches: p.svnBranchLayout!.explicitBranches,
          },
    deliverySettings: {
      ...p.deliverySettings,
      target: p.deliverySettings.target?.trim() || null,
    },
    setupCommands: p.setupCommands.map(commandValue),
    validationCommands: p.validationCommands.map(commandValue),
  }),
)

const deliveryModeOptions: SelectOption[] = [
  { value: 'Manual', label: '人工触发', meta: '审核 Diff 后手动交付' },
  { value: 'Automatic', label: '验证通过后自动交付', meta: '门禁全绿即自动推送' },
]

const agents = ref<AgentProfileDto[]>([]),
  agentsError = ref(''),
  branches = ref<BranchListDto | null>(null),
  operation = ref<OperationDto | null>(null),
  diagnosticError = ref(''),
  querying = ref(false)

const selected = computed(() => `${saved.value?.id}:${saved.value?.version}`),
  epoch = selectionEpoch(selected)

const active = computed(
  () =>
    operation.value &&
    ['Pending', 'Leased', 'Running', 'Reconciling'].includes(
      operation.value.status,
    ),
)

const statusLabels: Record<string, string> = {
  Pending: '排队中',
  Leased: '已领取',
  Running: '查询中',
  Reconciling: '等待运行核查',
  Succeeded: '已完成',
  Failed: '查询失败',
  Cancelled: '已取消',
}

let diagnosticRequest = 0
async function diagnostics() {
  const request = ++diagnosticRequest
  if (!saved.value) {
    branches.value = null
    operation.value = null
    return
  }
  const sameSelection = epoch(),
    valid = () => sameSelection() && request === diagnosticRequest,
    id = saved.value.id
  try {
    const value = await api<BranchListDto>(`/projects/${id}/branches`)
    const op = value.operationId
      ? await api<OperationDto>(`/operations/${value.operationId}`)
      : null
    if (valid()) {
      branches.value = value
      operation.value = op
      diagnosticError.value = ''
    }
  } catch (e) {
    if (valid()) diagnosticError.value = message(e)
  }
}

async function query() {
  if (!saved.value || dirty.value || querying.value || active.value) return
  querying.value = true
  diagnosticError.value = ''
  const valid = epoch()
  try {
    await api(`/projects/${saved.value.id}/branches/refresh`, 'POST', {
      operationId: crypto.randomUUID(),
      expectedVersion: saved.value.version,
    })
    feedback.info('Runner 正在查询仓库分支列表…', '分支诊断已发起')
    if (valid()) await diagnostics()
  } catch (e) {
    if (valid()) {
      const msg = message(e)
      diagnosticError.value = msg
      feedback.error(msg, '分支诊断失败')
    }
  } finally {
    querying.value = false
  }
}

poll(diagnostics, 2500)

watch(selected, () => {
  branches.value = null
  operation.value = null
  diagnosticError.value = ''
  void diagnostics()
})

onMounted(async () => {
  try {
    agents.value = (await api<AgentProfileDto[]>('/agent-profiles')).filter(
      (a) => a.role === 'Worker',
    )
  } catch (e) {
    agentsError.value = message(e)
  }
})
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
    <button type="button" class="text-button" @click="reload">
      重新加载配置
    </button>
  </div>
  <div v-if="notice" class="alert success" role="status">{{ notice }}</div>

  <div class="settings-columns">
    <section v-spotlight class="card spotlight list-panel">
      <div class="section-title">
        <h2>
          项目列表 <span class="count mono">{{ items.length }}</span>
        </h2>
        <button class="primary" :disabled="busy" @click="create">
          ＋ 新建项目
        </button>
      </div>
      <input
        v-model="search"
        type="search"
        class="search"
        placeholder="搜索项目名称"
        aria-label="搜索项目"
      />
      <p v-if="loading" class="empty-state">正在加载项目…</p>
      <p v-else-if="!filtered.length" class="empty-state">
        {{ search ? '没有匹配的项目' : '还没有项目，点击新建项目开始配置。' }}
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
              <RepositoryBadge :type="item.repositoryType" />
            </span>
            <span v-if="item.description" class="item-description">{{ item.description }}</span>
            <span class="mono item-path">{{ item.repositoryUrl }}</span>
            <span class="small muted mono">默认分支：{{ item.defaultBranch }}</span>
          </button>
        </div>
      </TransitionGroup>
    </section>

    <section v-spotlight class="card spotlight editor-panel">
      <template v-if="draft">
        <div class="section-title">
          <h2>{{ saved ? '编辑项目' : '新建项目' }}</h2>
          <StatusBadge v-if="dirty" tone="warning">未保存</StatusBadge>
          <span v-else class="muted small">版本 {{ saved?.version }}</span>
        </div>
        <form @submit.prevent="save">
          <fieldset :disabled="busy">
            <label>
              项目名称 <span class="required">*</span>
              <input
                v-model="draft.name"
                required
                maxlength="200"
                placeholder="例如：研发平台"
              />
            </label>
            <label>
              项目描述
              <textarea
                v-model="draft.description"
                rows="2"
                placeholder="简要说明项目用途"
              />
            </label>

            <h3>仓库配置</h3>
            <div class="segmented">
              <label>
                <input
                  v-model="draft.repositoryType"
                  type="radio"
                  value="Git"
                />
                Git
              </label>
              <label>
                <input
                  v-model="draft.repositoryType"
                  type="radio"
                  value="Svn"
                />
                SVN
              </label>
            </div>
            <label>
              仓库地址 <span class="required">*</span>
              <input
                v-model="draft.repositoryUrl"
                required
                placeholder="仓库 URL 或 Runner 可访问的本地路径"
                class="mono"
              />
            </label>

            <template v-if="draft.repositoryType === 'Svn' && draft.svnBranchLayout">
              <div class="form-grid">
                <label>
                  主干相对路径
                  <input
                    v-model="draft.svnBranchLayout.trunkPath"
                    placeholder="trunk（可留空）"
                    class="mono"
                  />
                </label>
                <label>
                  分支父目录
                  <input
                    v-model="draft.svnBranchLayout.branchesPath"
                    placeholder="branches（可留空）"
                    class="mono"
                  />
                </label>
              </div>
              <label>自定义分支映射</label>
              <div
                v-for="(mapping, index) in draft.svnBranchLayout.explicitBranches"
                :key="index"
                class="input-row"
              >
                <input
                  v-model="mapping.name"
                  required
                  placeholder="显示名称"
                  aria-label="分支名称"
                />
                <input
                  v-model="mapping.path"
                  required
                  placeholder="相对仓库路径"
                  aria-label="分支路径"
                  class="mono"
                />
                <button
                  type="button"
                  class="icon-button danger-hover"
                  aria-label="删除分支映射"
                  @click="draft.svnBranchLayout.explicitBranches.splice(index, 1)"
                >
                  ×
                </button>
              </div>
              <button
                type="button"
                class="text-button"
                @click="
                  draft.svnBranchLayout.explicitBranches.push({
                    name: '',
                    path: '',
                  })
                "
              >
                ＋ 添加分支映射
              </button>
            </template>

            <label>
              默认分支 / 路径 <span class="required">*</span>
              <input
                v-model="draft.defaultBranch"
                required
                class="mono"
                :placeholder="
                  draft.repositoryType === 'Git'
                    ? 'main'
                    : 'trunk 或 branches/release'
                "
              />
            </label>

            <div class="diagnostic">
              <div class="section-title">
                <strong>仓库分支诊断</strong>
                <button
                  type="button"
                  class="secondary"
                  :disabled="!saved || dirty || querying || !!active"
                  @click="query"
                >
                  {{ querying || active ? '查询处理中…' : '查询已保存配置' }}
                </button>
              </div>
              <p v-if="diagnosticError" class="error-text" role="alert">
                {{ diagnosticError }}
              </p>
              <template
                v-if="
                  branches &&
                  branches.projectId === saved?.id &&
                  branches.projectVersion === saved?.version
                "
              >
                <p v-if="operation" class="diagnostic-row">
                  <StatusBadge
                    :tone="operation.status === 'Failed' ? 'danger' : 'info'"
                  >
                    {{ statusLabels[operation.status] }}
                  </StatusBadge>
                  <span class="small muted">
                    配置 v{{ branches.projectVersion }}
                  </span>
                </p>
                <p v-if="operation?.error" class="error-text">
                  {{ operation.error.detail }}
                </p>
                <p v-if="branches.refreshedAtUtc" class="small muted mono">
                  最近成功查询：{{ date(branches.refreshedAtUtc) }}
                </p>
                <div class="branch-tags">
                  <span
                    v-for="branch in branches.branches"
                    :key="branch.key"
                    class="badge neutral mono"
                    :title="branch.location"
                  >
                    {{ branch.displayName }}
                  </span>
                </div>
                <p
                  v-if="branches.refreshedAtUtc && !branches.branches.length"
                  class="muted small"
                >
                  仓库中没有可选分支。
                </p>
              </template>
            </div>

            <h3>初始化命令</h3>
            <CommandEditor
              v-model:commands="draft.setupCommands"
              label="初始化命令"
            />

            <h3>验证命令</h3>
            <CommandEditor
              v-model:commands="draft.validationCommands"
              label="验证命令"
            />

            <label>
              项目说明
              <textarea
                v-model="draft.instructions"
                rows="4"
                placeholder="提供给 Agent 的开发约定、目录说明和注意事项"
              />
            </label>

            <details>
              <summary>高级配置 · 候选 Agent 与交付</summary>
              <p v-if="agentsError" class="error-text">{{ agentsError }}</p>
              <p v-if="!agents.length" class="muted small">
                暂无实施 Agent，可在 Agent 配置中创建。
              </p>
              <label v-for="agent in agents" :key="agent.id" class="checkbox">
                <input
                  v-model="draft.candidateAgentProfileIds"
                  type="checkbox"
                  :value="agent.id"
                />
                <span>{{ agent.name }}{{ agent.enabled ? '' : '（已禁用）' }}</span>
              </label>

              <div class="field-group">
                <label>交付模式</label>
                <UiSelect
                  v-model="draft.deliverySettings.mode"
                  :options="deliveryModeOptions"
                  aria-label="交付模式"
                />
              </div>

              <label>
                交付目标（可选）
                <input v-model="draft.deliverySettings.target" class="mono" />
              </label>
              <label>
                提交信息模板
                <input
                  v-model="draft.deliverySettings.commitMessageTemplate"
                  required
                  class="mono"
                />
              </label>
            </details>

            <div class="save-bar">
              <span class="muted small">
                {{ dirty ? '修改尚未保存' : '当前配置已保存' }}
              </span>
              <button type="button" class="secondary" @click="discard">
                放弃修改
              </button>
              <button class="primary" type="submit" :disabled="!dirty">
                {{ busy ? '保存中…' : '保存项目' }}
              </button>
            </div>
          </fieldset>
        </form>
      </template>
      <div v-else class="empty-state editor-empty">
        <div class="empty-symbol">◈</div>
        <span>从左侧选择一个项目查看配置，或点击“新建项目”。</span>
      </div>
    </section>
  </div>
</template>
