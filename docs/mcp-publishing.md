# Publishing through MCP

`https://ayende.com/blog/mcp` is an MCP server. It lets Claude, or any other MCP client, schedule posts. The skill in `skills/publish-blog-post` tells Claude how to use it.

## Setup

1. In the Google Cloud console, create an OAuth client of type "Web application". Add the redirect URI `https://ayende.com/blog/signin-google`.
2. Set `Google__ClientId` and `Google__ClientSecret` for the application.
3. Make sure that `AppSettings:MainUrl` is `https://ayende.com/blog`. Google sign-in, the OAuth server and the links in the emails use it. Google sign-in that starts on `www.ayende.com` moves to `ayende.com`, and stays there.
4. The email of the blog user must be the same as the email of the Google account. Sign-in never creates a user.
5. In Claude, add a custom connector with the URL `https://ayende.com/blog/mcp`. `https://www.ayende.com/blog/mcp` works as well.
6. Zip the `skills/publish-blog-post` folder, and upload it to Claude as a skill.
7. In the Claude settings, under Capabilities, allow network egress to `ayende.com`. Claude uploads images from its sandbox, which by default can connect only to package managers.

The proxy must let HTML in the body of `/blog/mcp`, and images of up to 10 MB on `/blog/image-upload/`, through to the application.

## How it works

- The application is its own OAuth 2.1 authorization server. Any client can register, but each one needs the approval of a user who signed in with Google. A password session is not enough.
- Access tokens work for one hour, and only on `/mcp`. Refresh tokens work once, for up to 90 days.
- To disconnect a client, delete its `OAuthTickets` documents. To stop all access of a user, disable the user.
- A new post is always scheduled. An edit of a published post is live immediately.
- Each edit, through MCP, the admin pages or MetaWeblog, first stores the previous version as a RavenDB revision. `restore_revision` goes back to one.
- Each new post, and each change of a published post through MCP, sends an email to the blog owner.
- A change of a published post through MCP sets `Social.DisableAutoPublish`, because each change of a post with the `social` tag can send a tweet again.
