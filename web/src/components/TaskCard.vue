<script setup lang="ts">
import type { TaskCardDto } from '../api/contracts.generated'
import { date } from '../composables/forms'
import { taskStatusMeta } from '../composables/tasks'
import RepositoryBadge from './RepositoryBadge.vue'
import StatusBadge from './StatusBadge.vue'

defineProps<{ card: TaskCardDto }>()
</script>

<template>
  <RouterLink :to="`/tasks/${card.id}`" class="task-card">
    <div class="task-card-top">
      <span class="mono task-number">{{ card.displayNumber }}</span>
      <StatusBadge v-if="card.cancelRequested" tone="warning"
        >正在取消</StatusBadge
      >
      <StatusBadge v-else :tone="taskStatusMeta[card.status].tone">{{
        card.displayStage
      }}</StatusBadge>
    </div>
    <strong class="task-card-title">{{ card.title }}</strong>
    <div class="task-card-project">{{ card.projectName }}</div>
    <div class="task-card-branch">
      <RepositoryBadge :type="card.repositoryType" />
      <span class="mono small muted">{{ card.sourceBranch.displayName }}</span>
    </div>
    <div class="task-card-agent small muted">
      {{ card.selectedAgentName || '待分配 Agent' }}
    </div>
    <p v-if="card.waitingReason" class="task-card-note warning-text">
      {{ card.waitingReason }}
    </p>
    <p v-else-if="card.latestProgress" class="task-card-note muted">
      {{ card.latestProgress }}
    </p>
    <div class="task-card-time small muted">
      {{ date(card.updatedAtUtc) }}
    </div>
  </RouterLink>
</template>
