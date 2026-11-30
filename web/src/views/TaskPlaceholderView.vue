<script setup lang="ts">
import { computed } from 'vue'
import { useRoute } from 'vue-router'
const route = useRoute()
const title = computed(() =>
  route.name === 'tasks'
    ? '任务看板'
    : route.name === 'task-new'
      ? '发布任务'
      : route.name === 'artifact'
        ? '任务成果'
        : route.name === 'task'
          ? '任务详情'
          : '页面不存在',
)
</script>
<template>
  <div class="page-heading">
    <div>
      <h1>{{ title }}</h1>
      <p>从项目配置开始，准备团队的自主任务工作空间。</p>
    </div>
  </div>
  <section class="card placeholder">
    <div class="empty-symbol">▦</div>
    <h2>
      {{
        route.name === 'not-found'
          ? '没有找到这个页面'
          : route.name === 'task' || route.name === 'artifact'
            ? '当前无法查询此任务或成果'
            : '项目与 Agent 配置已可使用'
      }}
    </h2>
    <p class="muted">
      {{
        route.name === 'not-found'
          ? '请检查地址，或从主导航重新进入。'
          : '任务发布与自动执行将在 M3 接入，成果与交付将在 M4 接入。'
      }}
    </p>
    <RouterLink class="primary button-link" to="/settings/projects"
      >配置项目</RouterLink
    >
  </section>
</template>
