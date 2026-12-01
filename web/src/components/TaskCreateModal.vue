<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import type {
  AttachmentDto,
  BranchListDto,
  BranchReference,
  OperationDto,
  ProjectDto,
  TaskDto,
  TaskValidationLimitsDto,
} from '../api/contracts.generated'
import { api, message, uploadAttachment } from '../api/client'
import { selectionEpoch } from '../composables/forms'
import { formatBytes } from '../composables/tasks'
import { useFeedback } from '../stores/feedback'
import RepositoryBadge from './RepositoryBadge.vue'
import UiModal from './UiModal.vue'
import UiSelect, { type SelectOption } from './UiSelect.vue'

const props = defineProps<{
  open: boolean
}>()

const emit = defineEmits<{
  close: []
  created: [task: TaskDto]
}>()

const feedback = useFeedback()

const projects = ref<ProjectDto[]>([])
const limits = ref<TaskValidationLimitsDto>({
  titleMaxLength: 200,
  descriptionMaxLength: 10000,
  acceptanceCriteriaMaxLength: 10000,
  inputMaxLength: 10000,
  attachmentMaxBytes: String(20 * 1024 * 1024),
})
const loadingProjects = ref(false)
const loadError = ref('')

const projectId = ref('')
const branchKey = ref('')
const branchList = ref<BranchListDto | null>(null)
const branchLoading = ref(false)
const branchError = ref('')

const title = ref('')
const description = ref('')
const acceptanceCriteria = ref('')
const attachments = ref<AttachmentDto[]>([])
const uploading = ref(false)
const uploadError = ref('')
const dragging = ref(false)

const submitting = ref(false)
const submitError = ref('')

const dirty = computed(
  () =>
    props.open &&
    !!(
      title.value.trim() ||
      description.value.trim() ||
      acceptanceCriteria.value.trim() ||
      attachments.value.length
    ),
)

const selectedProject = computed(
  () => projects.value.find((x) => x.id === projectId.value) ?? null,
)

const selectedBranch = computed<BranchReference | null>(
  () =>
    branchList.value?.branches.find((b) => b.key === branchKey.value) ?? null,
)

const projectOptions = computed<SelectOption[]>(() =>
  projects.value.map((p) => ({
    value: p.id,
    label: p.name,
    meta: p.defaultBranch,
    badge: p.repositoryType === 'Git' ? 'GIT' : 'SVN',
    tone: p.repositoryType === 'Git' ? 'warning' : 'info',
  })),
)

const branchOptions = computed<SelectOption[]>(() =>
  (branchList.value?.branches ?? []).map((b) => ({
    value: b.key,
    label: b.displayName,
    meta: b.displayName !== b.key ? b.key : b.location,
  })),
)

const readinessPercent = computed(() => {
  let score = 0
  if (selectedProject.value) score += 20
  if (selectedBranch.value) score += 20
  if (title.value.trim()) score += 20
  if (description.value.trim()) score += 20
  if (acceptanceCriteria.value.trim()) score += 20
  return score
})

const canSubmit = computed(
  () =>
    !submitting.value &&
    !uploading.value &&
    !branchLoading.value &&
    !!selectedBranch.value &&
    !!title.value.trim() &&
    !!description.value.trim() &&
    !!acceptanceCriteria.value.trim(),
)

const epoch = selectionEpoch(projectId)
let branchRequestSeq = 0
let lastSubmitSignature = ''
let submitOperationId = ''

function resetDraft() {
  title.value = ''
  description.value = ''
  acceptanceCriteria.value = ''
  attachments.value = []
  uploadError.value = ''
  submitError.value = ''
  lastSubmitSignature = ''
  submitOperationId = ''
}

async function initModal() {
  resetDraft()
  loadingProjects.value = true
  loadError.value = ''
  try {
    const [projectItems, limitData] = await Promise.all([
      api<ProjectDto[]>('/projects'),
      api<TaskValidationLimitsDto>('/tasks/limits'),
    ])
    projects.value = projectItems
    limits.value = limitData
    if (projectItems.length > 0) {
      const currentValid = projectItems.some((p) => p.id === projectId.value)
      if (!currentValid) {
        projectId.value = projectItems[0].id
      } else if (selectedProject.value && !branchList.value) {
        void loadBranches(selectedProject.value, false)
      }
    } else {
      projectId.value = ''
    }
  } catch (e) {
    loadError.value = message(e)
  } finally {
    loadingProjects.value = false
  }
}

async function loadBranches(project: ProjectDto, forceRefresh = false) {
  const reqId = ++branchRequestSeq
  const sameProject = epoch()
  const isCurrent = () =>
    sameProject() &&
    reqId === branchRequestSeq &&
    selectedProject.value?.id === project.id

  branchLoading.value = true
  branchError.value = ''
  try {
    let data = await api<BranchListDto>(`/projects/${project.id}/branches`)
    if (!isCurrent()) return

    if (forceRefresh || !data.refreshedAtUtc) {
      let opId = data.operationId
      if (forceRefresh || !opId) {
        const started = await api<{ operationId: string }>(
          `/projects/${project.id}/branches/refresh`,
          'POST',
          {
            operationId: crypto.randomUUID(),
            expectedVersion: project.version,
          },
        )
        opId = started.operationId
      }
      if (!isCurrent()) return

      const deadline = Date.now() + 45000
      while (Date.now() < deadline && isCurrent()) {
        const op = await api<OperationDto>(`/operations/${opId}`)
        if (!isCurrent()) return
        if (op.status === 'Succeeded') {
          data = await api<BranchListDto>(`/projects/${project.id}/branches`)
          break
        }
        if (op.status === 'Failed' || op.status === 'Cancelled') {
          throw new Error(op.error?.detail || '查询仓库分支失败')
        }
        await new Promise((resolve) => setTimeout(resolve, 600))
      }
    }

    if (!isCurrent()) return
    branchList.value = data
    if (data.branches.length > 0) {
      const def = data.branches.find((b) => b.key === project.defaultBranch)
      branchKey.value = (def ?? data.branches[0]).key
    } else {
      branchKey.value = ''
    }
    if (forceRefresh) {
      feedback.success(`已同步 ${data.branches.length} 个可用分支。`, '分支列表已更新')
    }
  } catch (e) {
    if (isCurrent()) {
      const msg = message(e)
      branchError.value = msg
      branchList.value = null
      branchKey.value = ''
      if (forceRefresh) feedback.error(msg, '刷新分支失败')
    }
  } finally {
    if (isCurrent()) branchLoading.value = false
  }
}

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) void initModal()
  },
  { immediate: true },
)

watch(projectId, () => {
  branchKey.value = ''
  branchList.value = null
  branchError.value = ''
  if (props.open && selectedProject.value) {
    void loadBranches(selectedProject.value, false)
  }
})

const onUnload = (event: BeforeUnloadEvent) => {
  if (dirty.value) {
    event.preventDefault()
    event.returnValue = ''
  }
}
window.addEventListener('beforeunload', onUnload)
onBeforeUnmount(() => window.removeEventListener('beforeunload', onUnload))

async function handleFiles(files: FileList | null) {
  if (!files || !files.length || uploading.value) return
  uploading.value = true
  uploadError.value = ''
  try {
    for (const file of Array.from(files)) {
      const dto = await uploadAttachment(file)
      attachments.value.push(dto)
    }
    feedback.success(`已成功上传 ${files.length} 个附件。`, '附件上传完成')
  } catch (e) {
    const msg = message(e)
    uploadError.value = msg
    feedback.error(msg, '附件上传失败')
  } finally {
    uploading.value = false
  }
}

function onFileChange(event: Event) {
  const input = event.target as HTMLInputElement
  void handleFiles(input.files)
  input.value = ''
}

function onDrop(event: DragEvent) {
  dragging.value = false
  void handleFiles(event.dataTransfer?.files ?? null)
}

function removeAttachment(id: string) {
  attachments.value = attachments.value.filter((a) => a.id !== id)
}

async function submit() {
  if (!canSubmit.value || !selectedProject.value || !selectedBranch.value) return
  submitError.value = ''

  const payload = {
    projectId: selectedProject.value.id,
    sourceBranch: selectedBranch.value,
    title: title.value.trim(),
    description: description.value.trim(),
    acceptanceCriteria: acceptanceCriteria.value.trim(),
    attachmentIds: attachments.value.map((a) => a.id),
  }
  const signature = JSON.stringify(payload)
  if (signature !== lastSubmitSignature) {
    lastSubmitSignature = signature
    submitOperationId = crypto.randomUUID()
  }

  submitting.value = true
  try {
    const created = await api<TaskDto>('/tasks', 'POST', {
      operationId: submitOperationId,
      ...payload,
    })
    resetDraft()
    feedback.success(`任务 ${created.displayNumber} 已进入自动编排队列。`, '任务已发布')
    emit('created', created)
    emit('close')
  } catch (e) {
    const msg = message(e)
    submitError.value = msg
    feedback.error(msg, '发布失败')
  } finally {
    submitting.value = false
  }
}

async function requestClose() {
  if (submitting.value) return
  if (dirty.value) {
    const ok = await feedback.confirm({
      title: '放弃未保存的修改？',
      message: '当前弹窗中仍有尚未发布的任务内容，关闭将清空已填内容。',
      confirmText: '放弃并关闭',
      cancelText: '继续编辑',
      tone: 'warning',
    })
    if (!ok) return
  }
  resetDraft()
  emit('close')
}
</script>

<template>
  <UiModal
    :open="open"
    title="发布任务"
    size="xl"
    :close-on-backdrop="false"
    @close="requestClose"
  >
    <div v-if="loadError" class="alert error" role="alert">{{ loadError }}</div>

    <div v-if="loadingProjects" class="empty-state">
      <span class="loader-ring" aria-hidden="true" />
      <span>正在加载项目配置…</span>
    </div>

    <div v-else-if="!projects.length" class="placeholder" style="padding: 36px 16px">
      <div class="empty-symbol">⚙</div>
      <h2>还没有可用项目</h2>
      <RouterLink
        class="primary button-link"
        to="/settings/projects"
        @click="emit('close')"
      >
        去配置项目
      </RouterLink>
    </div>

    <form v-else id="task-create-modal-form" @submit.prevent="submit">
      <fieldset :disabled="submitting">
        <div v-if="submitError" class="alert error" role="alert">
          {{ submitError }}
        </div>

        <div v-if="selectedProject" class="modal-project-strip">
          <div class="modal-project-meta">
            <RepositoryBadge :type="selectedProject.repositoryType" />
            <strong>{{ selectedProject.name }}</strong>
            <code v-if="selectedBranch" class="inline-code">{{ selectedBranch.key }}</code>
          </div>
          <div class="modal-project-meta mono small">
            <span>{{
              selectedProject.validationCommands.length
                ? `验证门禁 ${selectedProject.validationCommands.length} 条`
                : '无自动验证'
            }}</span>
            <span>·</span>
            <span>{{
              selectedProject.deliverySettings.mode === 'Automatic'
                ? '自动交付'
                : '人工交付'
            }}</span>
          </div>
        </div>

        <div class="form-grid">
          <div class="field-group" style="margin-top: 0">
            <label>所属项目 <span class="required">*</span></label>
            <UiSelect
              v-model="projectId"
              :options="projectOptions"
              placeholder="选择项目"
              aria-label="所属项目"
            />
          </div>

          <div class="field-group" style="margin-top: 0">
            <label>目标分支 <span class="required">*</span></label>
            <div class="branch-picker-row">
              <div class="branch-select-flex">
                <UiSelect
                  v-model="branchKey"
                  :options="branchOptions"
                  :disabled="branchLoading || !branchList?.branches.length"
                  :placeholder="
                    branchLoading
                      ? '正在加载分支…'
                      : branchList?.branches.length
                        ? '请选择分支'
                        : '无可用分支'
                  "
                  aria-label="目标分支"
                  searchable
                />
              </div>
              <button
                type="button"
                class="secondary"
                :disabled="branchLoading || !selectedProject"
                @click="selectedProject && loadBranches(selectedProject, true)"
              >
                {{ branchLoading ? '刷新中…' : '刷新分支' }}
              </button>
            </div>
            <p v-if="branchError" class="error-text" role="alert">
              {{ branchError }}
            </p>
            <p
              v-else-if="!branchLoading && branchList && !branchList.branches.length"
              class="error-text"
            >
              该仓库没有可选分支
            </p>
          </div>
        </div>

        <label>
          任务标题 <span class="required">*</span>
          <input
            v-model="title"
            required
            :maxlength="limits.titleMaxLength"
            placeholder="简明描述要完成的研发任务"
          />
          <span class="char-count small muted mono">
            {{ title.length }} / {{ limits.titleMaxLength }}
          </span>
        </label>

        <label>
          需求描述 <span class="required">*</span>
          <textarea
            v-model="description"
            required
            :maxlength="limits.descriptionMaxLength"
            rows="4"
            placeholder="说明背景、预期改动范围、架构约束及边界条件"
          />
          <span class="char-count small muted mono">
            {{ description.length }} / {{ limits.descriptionMaxLength }}
          </span>
        </label>

        <label>
          验收条件 <span class="required">*</span>
          <textarea
            v-model="acceptanceCriteria"
            required
            :maxlength="limits.acceptanceCriteriaMaxLength"
            rows="3"
            placeholder="列出清晰的验收标准与测试要求"
          />
          <span class="char-count small muted mono">
            {{ acceptanceCriteria.length }} / {{ limits.acceptanceCriteriaMaxLength }}
          </span>
        </label>

        <label>参考附件</label>
        <div
          class="upload-zone"
          :class="{ dragging }"
          @dragover.prevent="dragging = true"
          @dragleave="dragging = false"
          @drop.prevent="onDrop"
        >
          <input
            id="modal-task-attachments"
            type="file"
            multiple
            class="sr-only"
            @change="onFileChange"
          />
          <label for="modal-task-attachments" class="upload-trigger">
            {{
              uploading
                ? '正在上传附件…'
                : '拖入文件或截图，或点击选择上传'
            }}
          </label>
          <span class="small muted">
            单文件不超过 {{ formatBytes(limits.attachmentMaxBytes) }}
          </span>
        </div>

        <p v-if="uploadError" class="error-text" role="alert">
          {{ uploadError }}
        </p>

        <TransitionGroup
          v-if="attachments.length"
          name="list-kinetic"
          tag="ul"
          class="attachment-list"
        >
          <li v-for="att in attachments" :key="att.id">
            <span class="mono">{{ att.name }}</span>
            <span class="small muted mono">{{ formatBytes(att.lengthBytes) }}</span>
            <button
              type="button"
              class="text-button danger-text"
              @click="removeAttachment(att.id)"
            >
              移除
            </button>
          </li>
        </TransitionGroup>
      </fieldset>
    </form>

    <template #footer>
      <div class="modal-readiness">
        <div class="readiness-track" aria-hidden="true">
          <div class="readiness-fill" :style="{ width: `${readinessPercent}%` }" />
        </div>
        <span class="mono small muted">{{ readinessPercent }}%</span>
      </div>
      <button type="button" class="secondary" :disabled="submitting" @click="requestClose">
        取消
      </button>
      <button
        type="submit"
        form="task-create-modal-form"
        class="primary"
        :disabled="!canSubmit"
      >
        {{ submitting ? '发布中…' : '发布任务' }}
      </button>
    </template>
  </UiModal>
</template>
