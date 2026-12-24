# Change Requests
- Drop the Support of Teamplates (I want to do it in a different way)
- change the audio and screenshot recording (see recording below):
  - The recording button, recods audio only. Once it is stopped it is added to the attachment list
  - There is a separate screenshot button that takes a full screen shot and add it to the attachment list
  - The user can then choose an action, e.g. add to the Todo list
- add a bullseye button: that is recording the audio into a ringbuffer of 10 Minute and takes Screenshots every 10 seconds also in a ring buffer. 
- Fix bug in Chat, that when sent a promt it remains in the text field
- Add GUP support for STT it is currently very slow
- Add Streaming support for TTS, i.e. split the text in sentences and then convert each sentence after the other and playback while convertions of subsequent sentences are still converted.
- Worklog changes
  - Log every interaction with the app in the WorkLog, is used for time tracking
  - Log users inactivity in the work log
  - If user is active but not interacting with the app for 10 minutes, take a screenshot and create a worklog entry from there.
    Screenshots are stored for 5 days and then deleted
  - Each worklog entry can have an optional Jira ticket number, that is used to lot work in Jira Tempo
- Add Tasks Task Type WorkLog submission, after each day add a Task request for Worklog Cleanup and submission: 
```
├── Tasks/                             # One folder per request type
│   ├── WorkLogSubmission/
│   │   ├── config.json                # Adapter selection + settings (§5.1.2)
│   │   ├── Workflow/
│   │   │   ├── 01-Requests/           # Pointer files: yyyy-MM-dd-#####
│   │   │   ├── 02-AiActionProposals/  # Pointer files: yyyy-MM-dd-#####
│   │   │   └── 03-ApprovedActions/    # Pointer files: yyyy-MM-dd-#####-action-NN.ptr
│   │   │   (completed requests: pointer deleted, data folder kept)
│   │   └── Data/
│   │       └── yyyy/
│   │           └── MM/
│   │               └── dd/
│   │                   └── 0000/      # We will only have one request p
│   │                       ├── metadata.json
│   │                       ├── request.md    # contains the recorded worklog
│   │                       ├── proposal.md   # contains the cleaned up version by AI
│   │                       ├── action-01.md  # Instruct how to send the worklog to JIRA Tempo
│   │                       ├── action-02.md  # Instruct how to send the worklog to EasyStep or put it to a report in the LLM Wiki
│   │                       └── log.jsonl
```
- Gui Redesign of the Widget:
 ┌──────────────────────────────────────────┐
 │  ✉   💬  ◆  ⎇  📕  ▦           ◎ x □ │
 │  ● 📷 ┌───────────────────────────┐ ▷ v │
 │  📎 + │ Text Area for Prompt      │   ⚙ │
 │       └───────────────────────────┘      │
 └──────────────────────────────────────────┘
  - In the first row we have Icons that are representing the Request Types
    If there is a request of that type a green dot is overlayed
  - In the top Rigt corner we have a x Icon to minimize the App and the square icon to open the Maximized view in a browser
  - 📷 to take a screenshot
  - ●  Recording button: start audio recording
  - ◎  Bullseye button: Toggels record audio in a 10 minute RingBuffer and takes screenshots every 10s
  - 📎 to show the attachements a number overlay indicates how many of them we have, when clicking a popup with the list is showing.
  - + is used to add attachments or Prompt Templates
      - Text from Cipboard
      - Screenshots from chache (ringbuffer)
      - Audio from cache (ringbuffer)
      - Prompts:
        - Translate from German to English
        - Translate from English to German
        - Please explain 
        - Provide more detail to
        - Please help me to fix the attached error
        - Please summarize
  - ▷ to send the Prompt to a quick chat, the response is shown in a flyout
  - v shows a dropdown with more actions
    - Sends the prompt to a new chat
    - Add to todo List
    - Add to Work log
    - Refine the promt text with AI
    - Read aloud DE
    - Read aloud EN
    - Shows a popup to Pick Audio and Screenshots from cache
  - ⚙ Configurations, LLM with Key
  - The Widget should be resizable and the Text Area shold grow with it.

- Redesign of the Blazor screens:
  - remove the Title
  - I don't want a dedicated Todo List tab, it should displayed alongaside other Requsts in the Reqeust tab
  - Tabs should be in this order:
    - Requests
    - Chats
    - Wiki
    - WorkLog
  - The Request Tab should have separate tabs  (NN=Number of items in the Requests folder):
    - ToDo NN 
    - E-Mails NN
    - Teams NN
    - Jira NN
      - Tab with JQL for Open Veracode tickets
      - Tab with JQL for Unassigned MP tickets
      - Tab with JQL for Sprint Tickets without Epic
      - Tab with JQL for unresolved Blocker Tickets
    - GitLab NN 
      - Tab with Old unmerged Merge Requests
      - Tab with Old unmerged Branches
    - ToBeDocumented NN
    - WorkLogSubmissions NN
  - In each tab I want to have a horizontal split view
    - Top: filterable list of Requests (All, open, done)
    - Bottom: The detail of the selected Request with tabs for each file
    - Metadata.json (readonly)
    - Request.md (readonly)
    - Proposal.md (readonly)
    - Action-NN.md (editable with buttons to approve)
    - log.jsonl (readonly)