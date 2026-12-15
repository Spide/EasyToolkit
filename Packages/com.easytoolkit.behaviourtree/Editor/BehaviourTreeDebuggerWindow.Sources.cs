using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace Easy.BehaviourTree.Editor
{
    /// <summary>
    /// Runtime-source mode of the debugger window: shows agents of an <see cref="IBehaviourTreeDebugSource"/>
    /// (for example the Jobs runtime) with history, reasons, blackboard, hold, step and breakpoints.
    /// </summary>
    public sealed partial class BehaviourTreeDebuggerWindow
    {
        private const float SidePanelWidth = 340f;

        private bool sourceMode;
        private IBehaviourTreeDebugSource source;
        private int agentId = -1;
        private bool followLatest = true;
        private int historyBack;
        private int selectedNode = -1;
        private Vector2 sourceScroll;
        private Vector2 sidePanelScroll;
        private readonly List<BehaviourTreeDebugAgent> sourceAgents = new List<BehaviourTreeDebugAgent>();
        private readonly List<BehaviourTreeDebugNode> sourceNodes = new List<BehaviourTreeDebugNode>();
        private readonly List<BehaviourTreeDebugValue> sourceValues = new List<BehaviourTreeDebugValue>();
        private readonly BehaviourTreeDebugTick sourceTick = new BehaviourTreeDebugTick();
        private readonly List<Rect> sourceRects = new List<Rect>();
        private readonly List<List<int>> sourceChildren = new List<List<int>>();
        private readonly Dictionary<int, BehaviourTreeDebugNodeResult> tickResults = new Dictionary<int, BehaviourTreeDebugNodeResult>();
        private bool hasTick;

        private float layoutBottom = 44f;

        /// <summary>Bottom of the last layout control (cached from repaint, where layout rects are valid).</summary>
        private float LayoutBottom()
        {
            if (Event.current.type == EventType.Repaint)
                layoutBottom = GUILayoutUtility.GetLastRect().yMax + 2f;
            return layoutBottom;
        }

        private void DrawModeToggle()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                bool managed = GUILayout.Toggle(!sourceMode, "Managed trees", EditorStyles.toolbarButton, GUILayout.Width(110f));
                bool runtime = GUILayout.Toggle(sourceMode, "Runtime sources (" + BehaviourTreeDebugSources.All.Count + ")",
                    EditorStyles.toolbarButton, GUILayout.Width(170f));
                if (managed && sourceMode)
                    sourceMode = false;
                else if (runtime && !sourceMode)
                {
                    sourceMode = true;
                    TrySelectFromSelection();
                }

                GUILayout.FlexibleSpace();
            }
        }

        private void OnSelectionChangedForSources()
        {
            if (sourceMode)
                TrySelectFromSelection();
        }

        private bool TrySelectFromSelection()
        {
            var gameObject = Selection.activeGameObject;
            if (gameObject == null)
                return false;

            foreach (var component in gameObject.GetComponents<Component>())
            {
                if (component is IBehaviourTreeDebugTarget target
                    && target.TryGetDebugAgent(out var targetSource, out int targetAgent)
                    && targetSource != null)
                {
                    SelectAgent(targetSource, targetAgent);
                    return true;
                }
            }

            foreach (var candidate in BehaviourTreeDebugSources.All)
            {
                candidate.GetAgents(sourceAgents);
                foreach (var agent in sourceAgents)
                {
                    if (agent.Context == gameObject)
                    {
                        SelectAgent(candidate, agent.Id);
                        return true;
                    }
                }
            }

            return false;
        }

        private void SelectAgent(IBehaviourTreeDebugSource nextSource, int nextAgent)
        {
            if (ReferenceEquals(source, nextSource) && agentId == nextAgent)
                return;

            source = nextSource;
            agentId = nextAgent;
            selectedNode = -1;
            historyBack = 0;
            followLatest = true;
            if (source != null && agentId >= 0 && !source.IsWatched(agentId) && !source.SetWatched(agentId, true))
                ShowNotification(new GUIContent("All watch slots are in use; unwatch another agent."));
            RebuildSourceGraph();
        }

        private void DrawSourceMode()
        {
            if (source != null && !ContainsSource(source))
            {
                source = null;
                agentId = -1;
            }

            DrawSourceToolbar();
            if (source == null || agentId < 0 || !source.IsAlive(agentId))
            {
                EditorGUILayout.HelpBox(
                    BehaviourTreeDebugSources.All.Count == 0
                        ? "No runtime source is registered. Runtimes register while Play Mode runs (for example a BtWorldDebugSource)."
                        : "Pick a source and an agent, or select a GameObject whose component implements IBehaviourTreeDebugTarget.",
                    MessageType.Info);
                return;
            }

            if (sourceNodes.Count == 0)
                RebuildSourceGraph();

            DrawHistoryBar();
            RefreshSourceTick();

            float top = LayoutBottom();
            var graphRect = new Rect(0f, top, Mathf.Max(100f, position.width - SidePanelWidth), position.height - top);
            var panelRect = new Rect(graphRect.xMax, top, position.width - graphRect.xMax, position.height - top);
            DrawSourceGraph(graphRect);
            DrawSidePanel(panelRect);
        }

        private static bool ContainsSource(IBehaviourTreeDebugSource candidate)
        {
            foreach (var registered in BehaviourTreeDebugSources.All)
            {
                if (ReferenceEquals(registered, candidate))
                    return true;
            }

            return false;
        }

        private void DrawSourceToolbar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                var sources = BehaviourTreeDebugSources.All;
                var sourceNames = new string[Mathf.Max(1, sources.Count)];
                int current = -1;
                for (int i = 0; i < sources.Count; i++)
                {
                    sourceNames[i] = sources[i].DisplayName;
                    if (ReferenceEquals(sources[i], source))
                        current = i;
                }

                if (sources.Count == 0)
                    sourceNames[0] = "No sources";

                using (new EditorGUI.DisabledScope(sources.Count == 0))
                {
                    int next = EditorGUILayout.Popup(Mathf.Max(0, current), sourceNames, EditorStyles.toolbarPopup, GUILayout.Width(180f));
                    if (sources.Count > 0 && (next != current || source == null))
                    {
                        if (!ReferenceEquals(sources[next], source))
                            SelectAgent(sources[next], -1);
                    }
                }

                sourceAgents.Clear();
                source?.GetAgents(sourceAgents);
                var agentNames = new string[Mathf.Max(1, sourceAgents.Count)];
                int currentAgent = -1;
                for (int i = 0; i < sourceAgents.Count; i++)
                {
                    agentNames[i] = sourceAgents[i].Label;
                    if (sourceAgents[i].Id == agentId)
                        currentAgent = i;
                }

                if (sourceAgents.Count == 0)
                    agentNames[0] = "No agents";

                using (new EditorGUI.DisabledScope(sourceAgents.Count == 0))
                {
                    int nextAgent = EditorGUILayout.Popup(Mathf.Max(0, currentAgent), agentNames, EditorStyles.toolbarPopup, GUILayout.Width(260f));
                    if (sourceAgents.Count > 0 && (nextAgent != currentAgent))
                        SelectAgent(source, sourceAgents[nextAgent].Id);
                }

                if (GUILayout.Button("Use Selection", EditorStyles.toolbarButton, GUILayout.Width(96f)) && !TrySelectFromSelection())
                    ShowNotification(new GUIContent("The selection has no runtime agent."));

                bool alive = source != null && agentId >= 0 && source.IsAlive(agentId);
                using (new EditorGUI.DisabledScope(!alive))
                {
                    bool watched = alive && source.IsWatched(agentId);
                    bool nextWatched = GUILayout.Toggle(watched, "Watch", EditorStyles.toolbarButton, GUILayout.Width(56f));
                    if (alive && nextWatched != watched && !source.SetWatched(agentId, nextWatched))
                        ShowNotification(new GUIContent("All watch slots are in use."));

                    bool held = alive && source.IsHeld(agentId);
                    bool nextHeld = GUILayout.Toggle(held, held ? "Held" : "Hold", EditorStyles.toolbarButton, GUILayout.Width(48f));
                    if (alive && nextHeld != held)
                        source.SetHeld(agentId, nextHeld);

                    using (new EditorGUI.DisabledScope(!held))
                    {
                        if (GUILayout.Button("Step", EditorStyles.toolbarButton, GUILayout.Width(44f)))
                            source.Step(agentId);
                    }

                    if (alive && sourceAgents.Count > 0)
                    {
                        var context = sourceAgents.Find(a => a.Id == agentId).Context;
                        using (new EditorGUI.DisabledScope(context == null))
                        {
                            if (GUILayout.Button("Ping", EditorStyles.toolbarButton, GUILayout.Width(40f)))
                                EditorGUIUtility.PingObject(context);
                        }
                    }
                }

                GUILayout.FlexibleSpace();
            }
        }

        private void DrawHistoryBar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                int length = source.GetHistoryLength(agentId);
                followLatest = GUILayout.Toggle(followLatest, "Follow latest", EditorStyles.toolbarButton, GUILayout.Width(96f));
                if (followLatest)
                    historyBack = 0;

                using (new EditorGUI.DisabledScope(length <= 1))
                {
                    if (GUILayout.Button("<", EditorStyles.toolbarButton, GUILayout.Width(24f)))
                    {
                        followLatest = false;
                        historyBack = Mathf.Min(length - 1, historyBack + 1);
                    }

                    // Slider runs oldest (left) to latest (right).
                    int position = Mathf.Max(0, length - 1 - historyBack);
                    int nextPosition = Mathf.RoundToInt(GUILayout.HorizontalSlider(position, 0, Mathf.Max(0, length - 1), GUILayout.MinWidth(120f)));
                    if (nextPosition != position)
                    {
                        followLatest = nextPosition == length - 1;
                        historyBack = length - 1 - nextPosition;
                    }

                    if (GUILayout.Button(">", EditorStyles.toolbarButton, GUILayout.Width(24f)))
                    {
                        historyBack = Mathf.Max(0, historyBack - 1);
                        followLatest = historyBack == 0;
                    }
                }

                historyBack = Mathf.Clamp(historyBack, 0, Mathf.Max(0, length - 1));
                string label = length == 0
                    ? (source.IsWatched(agentId) ? "No ticks recorded yet" : "Not watched: no history")
                    : hasTick
                        ? string.Format(CultureInfo.InvariantCulture, "Tick {0}  t={1:0.00}s  {2}  ({3}/{4})",
                            sourceTick.TickId, sourceTick.Time, sourceTick.RootResult, length - historyBack, length)
                        : "";
                GUILayout.Label(label, EditorStyles.miniLabel, GUILayout.Width(260f));
            }
        }

        private void RefreshSourceTick()
        {
            tickResults.Clear();
            hasTick = source.GetHistoryLength(agentId) > 0 && source.TryGetTick(agentId, historyBack, sourceTick);
            if (hasTick)
            {
                foreach (var result in sourceTick.Results)
                    tickResults[result.NodeIndex] = result;
            }

            source.GetBlackboard(agentId, sourceValues);
        }

        private void RebuildSourceGraph()
        {
            sourceNodes.Clear();
            sourceRects.Clear();
            sourceChildren.Clear();
            if (source == null || agentId < 0 || !source.IsAlive(agentId))
                return;

            source.GetNodes(agentId, sourceNodes);
            for (int i = 0; i < sourceNodes.Count; i++)
            {
                sourceChildren.Add(new List<int>());
                sourceRects.Add(default);
            }

            for (int i = 0; i < sourceNodes.Count; i++)
            {
                int parent = sourceNodes[i].Parent;
                if (parent >= 0 && parent < sourceNodes.Count)
                    sourceChildren[parent].Add(i);
            }

            if (sourceNodes.Count > 0)
            {
                float nextX = 18f;
                LayoutSource(0, ref nextX);
            }
        }

        private float LayoutSource(int node, ref float nextX)
        {
            float y = 18f + sourceNodes[node].Depth * VerticalSpacing;
            var children = sourceChildren[node];
            if (children.Count == 0)
            {
                sourceRects[node] = new Rect(nextX, y, NodeWidth, NodeHeight);
                nextX += NodeWidth + HorizontalSpacing;
                return sourceRects[node].center.x;
            }

            float first = 0f, last = 0f;
            for (int i = 0; i < children.Count; i++)
            {
                float center = LayoutSource(children[i], ref nextX);
                if (i == 0) first = center;
                last = center;
            }

            sourceRects[node] = new Rect((first + last) * 0.5f - NodeWidth * 0.5f, y, NodeWidth, NodeHeight);
            return sourceRects[node].center.x;
        }

        private void DrawSourceGraph(Rect graphRect)
        {
            var content = new Rect(0f, 0f, graphRect.width - 16f, graphRect.height - 16f);
            foreach (var rect in sourceRects)
            {
                content.xMax = Mathf.Max(content.xMax, rect.xMax + 24f);
                content.yMax = Mathf.Max(content.yMax, rect.yMax + 24f);
            }

            sourceScroll = GUI.BeginScrollView(graphRect, sourceScroll, content);
            Handles.BeginGUI();
            for (int i = 0; i < sourceNodes.Count; i++)
            {
                foreach (int child in sourceChildren[i])
                {
                    bool active = tickResults.ContainsKey(child);
                    DrawSourceConnection(sourceRects[i], sourceRects[child], active);
                }
            }
            Handles.EndGUI();

            bool hasBreakpoint = source.TryGetBreakpoint(agentId, out int breakpointNode, out _);
            for (int i = 0; i < sourceNodes.Count; i++)
            {
                var rect = sourceRects[i];
                bool visited = tickResults.TryGetValue(i, out var result);
                var previous = GUI.backgroundColor;
                GUI.backgroundColor = !hasTick ? new Color(0.8f, 0.8f, 0.8f) : visited ? ResultColor(result.Result) : new Color(0.44f, 0.44f, 0.44f);
                GUI.Box(rect, GUIContent.none, EditorStyles.helpBox);
                GUI.backgroundColor = previous;

                if (i == selectedNode)
                {
                    Handles.BeginGUI();
                    Handles.DrawSolidRectangleWithOutline(rect, Color.clear, Color.white);
                    Handles.EndGUI();
                }

                var node = sourceNodes[i];
                string title = node.Title;
                if (hasBreakpoint && breakpointNode == i)
                    title = "● " + title;
                EditorGUI.LabelField(new Rect(rect.x + 8f, rect.y + 7f, rect.width - 16f, 18f), title, EditorStyles.boldLabel);
                EditorGUI.LabelField(new Rect(rect.x + 8f, rect.y + 27f, rect.width - 16f, 18f), node.Kind);
                EditorGUI.LabelField(new Rect(rect.x + 8f, rect.y + 46f, rect.width - 16f, 18f), node.Description ?? string.Empty, EditorStyles.miniLabel);
                string state = !hasTick ? "No data" : visited ? result.Result + "  #" + result.Order : "Not visited";
                if (visited && !string.IsNullOrEmpty(result.Reason))
                    state += "  (" + result.Reason + ")";
                EditorGUI.LabelField(new Rect(rect.x + 8f, rect.y + 65f, rect.width - 16f, 18f), state, EditorStyles.miniLabel);

                if (Event.current.type == EventType.MouseDown && rect.Contains(Event.current.mousePosition))
                {
                    selectedNode = i;
                    Event.current.Use();
                    Repaint();
                }
            }

            GUI.EndScrollView();
        }

        private static void DrawSourceConnection(Rect parent, Rect child, bool active)
        {
            var start = new Vector3(parent.center.x, parent.yMax, 0f);
            var end = new Vector3(child.center.x, child.yMin, 0f);
            var tangent = Vector3.up * 36f;
            var color = active ? new Color(1f, 0.85f, 0.3f) : new Color(0.45f, 0.45f, 0.45f);
            Handles.DrawBezier(start, end, start + tangent, end - tangent, color, null, active ? 3f : 2f);
        }

        private void DrawSidePanel(Rect panelRect)
        {
            GUILayout.BeginArea(panelRect, EditorStyles.helpBox);
            sidePanelScroll = EditorGUILayout.BeginScrollView(sidePanelScroll);

            EditorGUILayout.LabelField("Why", EditorStyles.boldLabel);
            if (selectedNode >= 0 && selectedNode < sourceNodes.Count)
            {
                var node = sourceNodes[selectedNode];
                EditorGUILayout.LabelField(node.Title, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(node.Kind + (string.IsNullOrEmpty(node.Description) ? string.Empty : ": " + node.Description), EditorStyles.wordWrappedMiniLabel);
                if (tickResults.TryGetValue(selectedNode, out var result))
                {
                    EditorGUILayout.LabelField("Result: " + result.Result + " (finish #" + result.Order + ")");
                    EditorGUILayout.LabelField(string.IsNullOrEmpty(result.Reason) ? "No reason recorded." : result.Reason, EditorStyles.wordWrappedLabel);
                }
                else
                {
                    EditorGUILayout.LabelField(hasTick ? "Not visited in this tick." : "No tick recorded.", EditorStyles.wordWrappedMiniLabel);
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label("Hold when it returns", EditorStyles.miniLabel);
                    if (GUILayout.Button("Failed", EditorStyles.miniButtonLeft)) source.SetBreakpoint(agentId, selectedNode, Result.FAILED);
                    if (GUILayout.Button("Success", EditorStyles.miniButtonMid)) source.SetBreakpoint(agentId, selectedNode, Result.SUCCESS);
                    if (GUILayout.Button("Running", EditorStyles.miniButtonMid)) source.SetBreakpoint(agentId, selectedNode, Result.RUNNING);
                    if (GUILayout.Button("Clear", EditorStyles.miniButtonRight)) source.SetBreakpoint(agentId, -1, null);
                }
            }
            else
            {
                EditorGUILayout.LabelField("Click a node to see why it returned its result.", EditorStyles.wordWrappedMiniLabel);
            }

            if (source.TryGetBreakpoint(agentId, out int breakpointNode, out var breakpointResult) && breakpointNode < sourceNodes.Count)
                EditorGUILayout.LabelField("Breakpoint: hold when '" + sourceNodes[breakpointNode].Title + "' returns " + breakpointResult, EditorStyles.wordWrappedMiniLabel);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Tick events", EditorStyles.boldLabel);
            if (!hasTick || sourceTick.Events.Count == 0)
                EditorGUILayout.LabelField("None", EditorStyles.miniLabel);
            else
                foreach (var line in sourceTick.Events)
                    EditorGUILayout.LabelField(line, EditorStyles.wordWrappedMiniLabel);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Blackboard (current)", EditorStyles.boldLabel);
            if (sourceValues.Count == 0)
                EditorGUILayout.LabelField("Empty", EditorStyles.miniLabel);
            foreach (var value in sourceValues)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    var style = value.ChangedInTick ? EditorStyles.boldLabel : EditorStyles.label;
                    EditorGUILayout.LabelField(value.Key, style, GUILayout.Width(140f));
                    EditorGUILayout.LabelField(value.Value + (value.ChangedInTick ? "  *" : string.Empty), style);
                }
            }

            EditorGUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private static Color ResultColor(Result result)
        {
            switch (result)
            {
                case Result.SUCCESS: return new Color(0.38f, 0.82f, 0.45f);
                case Result.RUNNING: return new Color(0.43f, 0.64f, 1f);
                default: return new Color(1f, 0.67f, 0.32f);
            }
        }
    }
}
