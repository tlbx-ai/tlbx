import SwiftUI

/// A local sample project. No workspace keys, host connections or shell processes are used.
struct DemoWorkspace: View {
    @Environment(\.dismiss) private var dismiss
    @State private var showTerminal = false
    @State private var applied = false
    @State private var completed: Set<Int> = [0]
    @State private var command = ""
    @State private var transcript: [String] = []
    @FocusState private var commandFocused: Bool

    private let tasks: [LocalizedStringKey] = ["Plan", "Build", "Ship"]
    private let canvas = Color(red: 13 / 255, green: 14 / 255, blue: 20 / 255)
    private let panel = Color(red: 22 / 255, green: 24 / 255, blue: 33 / 255)
    private let accent = Color(red: 123 / 255, green: 162 / 255, blue: 247 / 255)
    private let success = Color(red: 143 / 255, green: 214 / 255, blue: 148 / 255)
    private let addition = "+ <progress value={done} max={3} />"

    var body: some View {
        NavigationStack {
            GeometryReader { proxy in
                let panes = WorkspacePanes(proxy)
                // In short landscape windows the keyboard can leave only about
                // 100 points for the picker and a full 44-point command row.
                let inset: CGFloat = commandFocused && proxy.size.height < 150 ? 4 : 16
                VStack(spacing: 0) {
                    if !panes.split {
                        Picker("Offline demo", selection: $showTerminal) {
                            Text("Review").tag(false)
                            Text("Terminal").tag(true)
                        }
                        .pickerStyle(.segmented)
                        .padding(.horizontal)
                        .padding(.vertical, inset)
                    }
                    // Keep the command field in the same hierarchy as the display changes.
                    ZStack {
                        if panes.split || !showTerminal {
                            ScrollView {
                                VStack(alignment: .leading, spacing: 16) {
                                    review
                                    preview
                                }
                                .padding([.horizontal, .bottom])
                            }
                            .padding(.top, panes.split ? 12 : 0)
                            .padding(panes.first)
                        }
                        if panes.split || showTerminal {
                            terminal
                                .padding(.bottom, inset)
                                .padding(.top, panes.split ? 12 : 0)
                                .padding(panes.second)
                        }
                    }
                }
                .frame(maxWidth: panes.split ? .infinity : 680)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .padding(panes.single)
            }
            .background(canvas.ignoresSafeArea())
            .navigationTitle("Offline demo")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button {
                        applied = false
                        completed = [0]
                        transcript.removeAll()
                        command = ""
                        selectReview()
                    } label: {
                        Label("Reset demo", systemImage: "arrow.counterclockwise")
                    }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
        }
        .preferredColorScheme(.dark)
        .tint(accent)
    }

    private func selectReview() {
        commandFocused = false
        showTerminal = false
    }

    private var review: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Label("Agent", systemImage: "sparkles")
                    .foregroundStyle(accent)
                Spacer()
                Text(verbatim: "tasks / main")
                    .font(.system(.caption, design: .monospaced))
                    .foregroundStyle(.secondary)
            }
            .font(.subheadline.weight(.semibold))
            if applied {
                Label("Change applied", systemImage: "checkmark.circle.fill")
                    .foregroundStyle(success)
            } else {
                Text("Show a progress bar above the task list?")
            }
            VStack(alignment: .leading, spacing: 0) {
                Text(verbatim: "src/Tasks.jsx")
                    .foregroundStyle(.secondary)
                    .padding(10)
                Text(verbatim: addition)
                    .foregroundStyle(success)
                    .padding(10)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(success.opacity(0.1))
            }
            .font(.system(.footnote, design: .monospaced))
            .background(canvas, in: RoundedRectangle(cornerRadius: 8))
            Button {
                selectReview()
                applied.toggle()
            } label: {
                Group {
                    if applied { Text("Undo change") } else { Text("Apply change") }
                }
                .frame(maxWidth: .infinity, minHeight: 32)
                .font(.headline)
                .foregroundStyle(canvas)
            }
            .buttonStyle(.borderedProminent)
        }
        .padding()
        .background(panel, in: RoundedRectangle(cornerRadius: 16))
    }

    private var preview: some View {
        VStack(alignment: .leading, spacing: 0) {
            Label("Preview", systemImage: "rectangle.on.rectangle")
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(.secondary)
                .padding(.bottom, 12)
            Divider()
            HStack {
                Text("Tasks").font(.title2.bold())
                Spacer()
                Text(verbatim: "\(completed.count) / \(tasks.count)")
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
            }
            .padding(.vertical, 12)
            if applied {
                ProgressView(value: Double(completed.count), total: Double(tasks.count))
                    .tint(success)
                    .padding(.bottom, 8)
            }
            ForEach(tasks.indices, id: \.self) { index in
                let checked = completed.contains(index)
                Button {
                    selectReview()
                    if checked { completed.remove(index) } else { completed.insert(index) }
                } label: {
                    HStack(spacing: 12) {
                        Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                            .foregroundStyle(checked ? success : accent)
                        Text(tasks[index]).strikethrough(checked).foregroundStyle(.primary)
                    }
                    .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(checked ? .isSelected : [])
            }
        }
        .padding()
        .background(panel, in: RoundedRectangle(cornerRadius: 16))
    }

    private var terminal: some View {
        ScrollViewReader { reader in
            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    Text("Simulated terminal. Commands run only in this demo.")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                    ViewThatFits(in: .horizontal) {
                        HStack { quickCommands }
                        VStack(alignment: .leading) { quickCommands }
                    }
                    ForEach(transcript.indices, id: \.self) { index in
                        Text(verbatim: transcript[index])
                            .font(.system(.callout, design: .monospaced))
                            .textSelection(.enabled)
                    }
                    HStack {
                        Text(verbatim: "$").foregroundStyle(accent)
                        TextField("Command", text: $command)
                            .focused($commandFocused)
                            .onChange(of: commandFocused) { focused in
                                if focused { showTerminal = true }
                            }
                            .textInputAutocapitalization(.never)
                            .autocorrectionDisabled()
                            .submitLabel(.go)
                            .onSubmit { run(command) }
                        Button {
                            run(command)
                        } label: {
                            Label("Run", systemImage: "arrow.up.circle.fill")
                                .labelStyle(.iconOnly)
                                .font(.title2)
                                .frame(width: 44, height: 44)
                        }
                        .disabled(command.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                    .font(.system(.body, design: .monospaced))
                    .id("input")
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding()
            }
            .onChange(of: transcript) { _ in reader.scrollTo("input", anchor: .bottom) }
            .onGeometryChange(for: CGSize.self) { $0.size } action: { _ in
                // SwiftUI keeps the caret visible, but can otherwise clip the taller Run button.
                if commandFocused { reader.scrollTo("input", anchor: .bottom) }
            }
            .scrollDismissesKeyboard(.interactively)
            .background(panel, in: RoundedRectangle(cornerRadius: 16))
            .padding(.horizontal)
        }
    }

    private var quickCommands: some View {
        ForEach(["git status", "git diff", "clear"], id: \.self) { action in
            Button(action) { run(action) }
                .font(.system(.footnote, design: .monospaced))
                .buttonStyle(.bordered)
                .fixedSize()
        }
    }

    private func run(_ input: String) {
        showTerminal = true
        let line = input.trimmingCharacters(in: .whitespacesAndNewlines)
        command = ""
        let output: String
        switch line {
        case "": return
        case "clear":
            transcript.removeAll()
            return
        case "git status":
            output =
                "On branch main\n"
                + (applied ? "modified: src/Tasks.jsx" : "nothing to commit, working tree clean")
        case "git diff":
            output =
                applied
                ? "--- a/src/Tasks.jsx\n+++ b/src/Tasks.jsx\n@@ -3,0 +4 @@\n" + addition : ""
        default:
            output = String(localized: "Try one of the commands above.")
        }
        transcript.append("$ " + line.prefix(128) + (output.isEmpty ? "" : "\n" + output))
        if transcript.count > 30 { transcript.removeFirst() }
    }
}
